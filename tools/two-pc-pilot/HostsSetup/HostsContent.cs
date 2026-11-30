using System.Text;

namespace WorkControl.PilotHostsSetup;

public static class HostsContent
{
    public static byte[]? RemoveOwnedEntry(byte[] before)
    {
        const string tag = "# WorkControl-Pilot2PC";
        var ownedLine = Encoding.ASCII.GetBytes($"\r\n192.168.1.215 workcontrol-pilot.test {tag}\r\n");
        var index = before.AsSpan().IndexOf(ownedLine);
        if (index < 0)
        {
            if (before.AsSpan().IndexOf(Encoding.ASCII.GetBytes(tag)) >= 0)
                throw new InvalidOperationException("Тестовая запись была изменена; автоматическое удаление остановлено.");
            return null;
        }
        if (before.AsSpan(index + ownedLine.Length).IndexOf(ownedLine) >= 0)
            throw new InvalidOperationException("Найдено несколько тестовых записей; файл hosts не изменён.");
        var after = new byte[before.Length - ownedLine.Length];
        before.AsSpan(0, index).CopyTo(after);
        before.AsSpan(index + ownedLine.Length).CopyTo(after.AsSpan(index));
        return after;
    }
}
