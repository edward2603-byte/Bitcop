using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using Microsoft.Data.Sqlite;
using WorkControl.Agent;
using Xunit;
using Xunit.Abstractions;

namespace WorkControl.Api.Tests;

public sealed class Task022QueueResourceBenchmarks(ITestOutputHelper output)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Synthetic_queue_reports_cpu_io_and_preserves_every_unconfirmed_event(bool offline)
    {
        var path = Path.Combine(Path.GetTempPath(), $"workcontrol-queue-resource-{Guid.NewGuid():N}.db");
        try
        {
            var store = new LocalEventStore(path); store.Initialize();
            var handler = new ReceiptHandler();
            using var client = new HttpClient(handler);
            var dispatcher = new AgentEventDispatcher(client, store);
            var credential = new AgentCredential(Guid.NewGuid(), "synthetic");
            var now = DateTimeOffset.UtcNow;
            var ids = new HashSet<Guid>();
            using var process = Process.GetCurrentProcess();
            process.Refresh(); var cpu = process.TotalProcessorTime; var io = ReadIo(process);
            var watch = Stopwatch.StartNew();
            for (var i = 0; i < 120; i++)
            {
                var id = Guid.NewGuid(); ids.Add(id);
                store.Enqueue(new AgentControlEvent(id, "SYNTHETIC", "activity.status", now.AddSeconds(i * 30), "{\"state\":\"active\",\"testMode\":\"synthetic\"}"));
                if (!offline) await dispatcher.FlushAsync("http://localhost:5080", credential);
            }
            watch.Stop(); process.Refresh(); var afterIo = ReadIo(process);
            var cpuMs = (process.TotalProcessorTime - cpu).TotalMilliseconds;
            var workingSet = process.WorkingSet64; var privateBytes = process.PrivateMemorySize64;
            var pending = store.GetPendingCount();
            Assert.Equal(offline ? 120 : 0, pending);
            if (offline) Assert.True(ids.SetEquals(store.GetPending().Select(e => e.EventId)));
            long Size(string suffix) => File.Exists(path + suffix) ? new FileInfo(path + suffix).Length : 0;
            output.WriteLine($"Queue only, offline={offline}; 120 synthetic events generated in a burst, no real-time idle interval or WPF: elapsed={watch.Elapsed.TotalMilliseconds:F3}ms CPU={cpuMs:F3}ms; process workingSetAfter={workingSet} privateBytesAfter={privateBytes}; processIORead={afterIo.ReadBytes - io.ReadBytes} processIOWrite={afterIo.WriteBytes - io.WriteBytes}; db={Size("")} wal={Size("-wal")} shm={Size("-shm")}; pending={pending}. Whole test process counters, not physical disk or client machine usage.");
            await dispatcher.FlushAsync("http://localhost:5080", credential);
            Assert.Equal(0, store.GetPendingCount());
            Assert.True(ids.SetEquals(handler.Received));
            Assert.Equal(120, handler.Count);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(path + suffix);
        }
    }

    private sealed class ReceiptHandler : HttpMessageHandler
    {
        public HashSet<Guid> Received { get; } = [];
        public int Count { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var item = await request.Content!.ReadFromJsonAsync<AgentControlEvent>(cancellationToken);
            Assert.NotNull(item); Count++;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new AgentEventReceipt(item.EventId, !Received.Add(item.EventId), DateTimeOffset.UtcNow)) };
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes;
    }
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessIoCounters(IntPtr process, out IoCounters counters);
    private static IoCounters ReadIo(Process process)
    {
        if (!GetProcessIoCounters(process.Handle, out var value)) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        return value;
    }
}
