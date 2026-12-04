using System.Diagnostics;

var repo = Directory.GetCurrentDirectory();
if (!File.Exists(Path.Combine(repo, "manager.bat"))) { Console.Error.WriteLine("Запустите сборку из корня проекта."); return 1; }
var id = Guid.NewGuid().ToString("N");
var target = Path.Combine(repo, "release", "two-pc-pilot", "builds", id);
var web = Path.Combine(repo, "src", "web");
Directory.CreateDirectory(target);
try
{
    async Task Run(string program, params string[] arguments)
    {
        Console.WriteLine($"Сборка: {program} {string.Join(' ', arguments)}");
        // npm.cmd requires cmd.exe on Windows; arguments are fixed project-controlled values.
        var info = program == "npm"
            ? new ProcessStartInfo("cmd.exe", "/d /c npm " + string.Join(' ', arguments.Select(a => "\"" + a + "\"")))
            : new ProcessStartInfo(program);
        if (program != "npm") foreach (var argument in arguments) info.ArgumentList.Add(argument);
        info.WorkingDirectory = repo;
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Не удалось запустить средство сборки.");
        await process.WaitForExitAsync();
        if (process.ExitCode != 0) throw new InvalidOperationException($"{program}: код ошибки {process.ExitCode}.");
    }
    await Run("npm", "--prefix", web, "ci", "--no-audit", "--no-fund");
    await Run("npm", "--prefix", web, "run", "build");
    async Task Publish(string project, string directory, bool selfContained = true)
    {
        var args = new List<string> { "publish", project, "-c", "Release", "-r", "win-x64", "--self-contained", selfContained ? "true" : "false", "-p:UseAppHost=true", "-o", Path.Combine(target, directory) };
        await Run("dotnet", args.ToArray());
    }
    await Publish("src/server/WorkControl.Api/WorkControl.Api.csproj", "server");
    var wwwroot = Path.Combine(target, "server", "wwwroot");
    foreach (var directory in Directory.EnumerateDirectories(Path.Combine(web, "dist"), "*", SearchOption.AllDirectories))
        Directory.CreateDirectory(Path.Combine(wwwroot, Path.GetRelativePath(Path.Combine(web, "dist"), directory)));
    Directory.CreateDirectory(wwwroot);
    foreach (var file in Directory.EnumerateFiles(Path.Combine(web, "dist"), "*", SearchOption.AllDirectories))
        File.Copy(file, Path.Combine(wwwroot, Path.GetRelativePath(Path.Combine(web, "dist"), file)), true);
    await Publish("src/agent/WorkControl.Agent/WorkControl.Agent.csproj", "agent");
    await Publish("tools/two-pc-pilot/ClientSetup/WorkControl.PilotClientSetup.csproj", "client-setup");
    await Publish("tools/two-pc-pilot/HostsSetup/WorkControl.HostsSetup.csproj", "hosts-setup");
    await Publish("tools/two-pc-pilot/ManagedSetup/WorkControl.ManagedSetup.csproj", "managed-setup", false);
    await Publish("tools/two-pc-pilot/ServerLauncher/WorkControl.PilotServerLauncher.csproj", "server-launcher");
    await Run("dotnet", "run", "--project", "tools/two-pc-pilot/Packager/WorkControl.PilotPackager.csproj", "-c", "Release", "--", "--build", id);
    Console.WriteLine("Готовая сборка: " + target);
    Console.WriteLine("Работающий сервер и существующие архивы не изменены.");
    return 0;
}
catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
{
    Console.Error.WriteLine("Сборка не завершена: " + ex.Message);
    Console.Error.WriteLine("Частичная сборка сохранена: " + target);
    return 1;
}
