using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using WorkControl.Packaging;
using Xunit;

namespace WorkControl.Api.Tests;

public sealed class PackageArchiveTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "workcontrol-package-tests-" + Guid.NewGuid().ToString("N"));
    public PackageArchiveTests() => Directory.CreateDirectory(_root);
    public void Dispose() => Directory.Delete(_root, true);

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public void Every_file_survives_roundtrip_and_identical_runtime_is_stored_once(bool compact)
    {
        var source = Path.Combine(_root, "source");
        Directory.CreateDirectory(Path.Combine(source, "agent")); Directory.CreateDirectory(Path.Combine(source, "setup"));
        var data = new byte[5000]; new Random(22).NextBytes(data);
        File.WriteAllBytes(Path.Combine(source, "agent", "runtime.dll"), data);
        File.WriteAllBytes(Path.Combine(source, "setup", "runtime.dll"), data);
        File.WriteAllText(Path.Combine(source, "manifest.json"), "{}");
        var zip = Path.Combine(_root, "package.zip"); var hash = PackageArchive.Create(source, zip, compact);
        using (var read = ZipFile.OpenRead(zip)) Assert.Equal(compact ? 2 : 0, read.Entries.Count(e => e.FullName.StartsWith("blobs/")));
        using var stream = File.OpenRead(zip); var target = Path.Combine(_root, "unpacked");
        PackageArchive.Extract(stream, hash, target);
        Assert.Equal(3, Directory.GetFiles(target, "*", SearchOption.AllDirectories).Length);
        foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
            Assert.Equal(File.ReadAllBytes(file), File.ReadAllBytes(Path.Combine(target, Path.GetRelativePath(source, file))));
        Assert.Throws<InvalidDataException>(() => PackageArchive.Extract(stream, hash, target));
    }

    [Theory]
    [InlineData("../outside.txt")] [InlineData("/absolute.txt")] [InlineData("C:/absolute.txt")]
    [InlineData("agent/../../outside.txt")] [InlineData("agent/CON.txt")]
    [InlineData("agent/name. ")] [InlineData("agent/name:stream")] [InlineData("agent\\name.txt")]
    [InlineData("agent/data.db")] [InlineData("agent/server.pfx")]
    public void Unsafe_archive_is_rejected_before_any_target_file(string name)
    {
        using var payload = Archive((name, "bad")); var target = Path.Combine(_root, "unpack");
        Assert.Throws<InvalidDataException>(() => PackageArchive.Extract(payload, Hash(payload), target));
        Assert.False(Directory.Exists(target));
    }

    [Fact]
    public void Duplicate_case_insensitive_paths_and_wrong_outer_hash_are_rejected()
    {
        using var payload = Archive(("file.txt", "one"), ("FILE.txt", "two"));
        var target = Path.Combine(_root, "unpack");
        Assert.Throws<InvalidDataException>(() => PackageArchive.Extract(payload, Hash(payload), target));
        Assert.Throws<InvalidDataException>(() => PackageArchive.Extract(payload, new string('0', 64), target));
        Assert.False(Directory.Exists(target));
    }

    [Fact]
    public void Missing_required_installer_is_rejected_before_creating_a_directory()
    {
        using var payload = Archive(("manifest.json", "{}"));
        var target = Path.Combine(_root, "missing-required");
        Assert.Throws<InvalidDataException>(() => PackageArchive.Extract(payload, Hash(payload), target, ["setup/WorkControl.PilotClientSetup.exe"]));
        Assert.False(Directory.Exists(target));
    }

    [Fact]
    public void Missing_blob_and_content_hash_mismatch_are_not_accepted()
    {
        var hash = new string('A', 64); var blob = "blobs/" + hash;
        var index = JsonSerializer.Serialize(new PackageArchive.PackageIndex(2, [new("agent/test.dll", blob, hash, 3)]));
        using var missing = Archive(("workcontrol-package-v2.json", index));
        Assert.Throws<InvalidDataException>(() => PackageArchive.Extract(missing, Hash(missing), Path.Combine(_root, "missing")));
        using var corrupt = Archive(("workcontrol-package-v2.json", index), (blob, "bad"));
        var target = Path.Combine(_root, "corrupt");
        Directory.CreateDirectory(target);
        Assert.Throws<InvalidDataException>(() => PackageArchive.Extract(corrupt, Hash(corrupt), target));
        Assert.True(Directory.Exists(target));
        Assert.Empty(Directory.EnumerateFileSystemEntries(target));
    }

    [Fact]
    public void Atomic_publish_preserves_previous_installer_on_failed_verification_or_file_lock()
    {
        var target = Path.Combine(_root, "current.exe");
        var candidate = Path.Combine(_root, "candidate.exe");
        File.WriteAllText(target, "previous verified installer");
        File.WriteAllText(candidate, "new verified installer");
        string hash; using (var stream = File.OpenRead(candidate)) hash = Convert.ToHexString(SHA256.HashData(stream));

        Assert.Throws<InvalidDataException>(() => AtomicFilePublisher.Publish(candidate, target, new string('0', 64)));
        Assert.Equal("previous verified installer", File.ReadAllText(target));
        Assert.True(File.Exists(candidate));

        using (var locked = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.ThrowsAny<IOException>(() => AtomicFilePublisher.Publish(candidate, target, hash));
        Assert.Equal("previous verified installer", File.ReadAllText(target));
        Assert.True(File.Exists(candidate));

        AtomicFilePublisher.Publish(candidate, target, hash);
        Assert.Equal("new verified installer", File.ReadAllText(target));
        Assert.False(File.Exists(candidate));
    }

    [Fact]
    public void Cleanup_refuses_unexpected_or_changed_files_and_preserves_everything()
    {
        var work = Path.Combine(_root, "owned-work"); Directory.CreateDirectory(work);
        File.WriteAllText(Path.Combine(work, "expected.txt"), "expected");
        var inventory = OwnedDirectory.Capture(work);
        File.WriteAllText(Path.Combine(work, "unexpected.txt"), "retain");
        Assert.Throws<InvalidDataException>(() => OwnedDirectory.DeleteCaptured(work, inventory));
        Assert.Equal("expected", File.ReadAllText(Path.Combine(work, "expected.txt")));
        Assert.Equal("retain", File.ReadAllText(Path.Combine(work, "unexpected.txt")));
        File.Delete(Path.Combine(work, "unexpected.txt"));
        File.WriteAllText(Path.Combine(work, "expected.txt"), "changed");
        Assert.Throws<InvalidDataException>(() => OwnedDirectory.DeleteCaptured(work, inventory));
        Assert.Equal("changed", File.ReadAllText(Path.Combine(work, "expected.txt")));
    }

    private static MemoryStream Archive(params (string Name, string Text)[] files)
    {
        var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, true))
            foreach (var (name, value) in files) { using var writer = new StreamWriter(zip.CreateEntry(name).Open()); writer.Write(value); }
        stream.Position = 0; return stream;
    }
    private static string Hash(Stream stream) { stream.Position = 0; var hash = Convert.ToHexString(SHA256.HashData(stream)); stream.Position = 0; return hash; }
}
