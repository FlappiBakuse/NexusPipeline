using System.Reflection;
using NexusPipeline.Core.Extensions;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Host.Composition;
using NexusPipeline.Host.Desktop;
using NexusPipeline.Host.Lifecycle;
using NexusPipeline.Platform.Storage;

if (OperatingSystem.IsWindows() && args.Length > 0 && args[0] is "serve" or "control" or "--version")
    DesktopConsole.AttachParent();

var interactiveDesktopLaunch = args.Length == 0 && OperatingSystem.IsWindows();
if (interactiveDesktopLaunch)
{
    var application = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
    if (!StringComparer.OrdinalIgnoreCase.Equals(Path.GetFileName(Environment.ProcessPath), ApplicationTree.HostEntry))
    {
        Console.Error.WriteLine("Start the assembled application or supply an explicit runtime root.");
        return 2;
    }
    args = ["desktop", "--runtime-root", Path.Combine(application, "runtime"), "--port", "saved"];
}

if (args is ["install-bundle", "--runtime-root", var installationRoot, "--bundle", var bundleRoot] && OperatingSystem.IsWindows())
    return await DesktopStartup.RunAsync(installationRoot, 0, installationBundle: (bundleRoot, ExtensionStoreChannel.Stable), nativeClientProcessId: default, startupLease: null, maintenanceRestart: false, launchDesktop: false, resumeWindow: null, showStartupProgress: false);

#if NEXUS_TEST_HOST
if (args is ["install-bundle", "--runtime-root", var testRoot, "--bundle", var testBundle, "--channel", "develop"] && OperatingSystem.IsWindows())
    return await DesktopStartup.RunAsync(testRoot, 0, installationBundle: (testBundle, ExtensionStoreChannel.Develop), nativeClientProcessId: default, startupLease: null, maintenanceRestart: false, launchDesktop: false, resumeWindow: null, showStartupProgress: false);
#endif

if (args is ["--mumu-live-capture-worker"] && OperatingSystem.IsWindows())
    return await NexusPipeline.Platform.Media.MuMuLiveWorker.RunAsync();

if (args is ["--mumu-capture-worker"] && OperatingSystem.IsWindows())
    return await NexusPipeline.Platform.Media.MuMuCaptureWorker.RunAsync();

if (args is ["--window-capture-worker"] && OperatingSystem.IsWindows())
    return await NexusPipeline.Platform.Media.WindowCaptureWorker.RunAsync();

if (args is ["control", .. var command])
{
    Console.InputEncoding = new System.Text.UTF8Encoding(false);
    Console.OutputEncoding = new System.Text.UTF8Encoding(false);
    return command is ["menu", .. var menu]
        ? await NexusPipeline.Host.Control.Cli.ControlMenu.RunAsync(menu, null, null, null)
        : await NexusPipeline.Host.Control.Cli.ControlCli.RunAsync(command);
}

#if NEXUS_FAST_BUILD
if (args is ["maintenance-apply" or "maintenance-start" or "update-session", ..])
{
    Console.Error.WriteLine(NexusPipeline.Platform.Maintenance.HostUpdateService.ProductUpdatesUnavailable);
    return 1;
}
#endif

if (args is ["maintenance-apply", ..] && OperatingSystem.IsWindows())
    return await NexusPipeline.Host.Lifecycle.MaintenanceApplication.RunAsync(args);

if (args is ["maintenance-start", ..] && OperatingSystem.IsWindows())
    return await NexusPipeline.Host.Lifecycle.MaintenanceHostStart.RunAsync(args);

if (args is ["update-session", var windowPid] && OperatingSystem.IsWindows() &&
    int.TryParse(windowPid, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var window) && window > 0)
    return await NexusPipeline.Host.Lifecycle.UpdateWindowHost.RunAsync(window);

if (args is ["--version"])
{
    Console.WriteLine(Assembly.GetExecutingAssembly().GetName().Version);
    return 0;
}

UpdateWindowIntent? debugWindow = null;
if (OperatingSystem.IsWindows() && args is ["debug-resume", var predecessor, var creation, "serve" or "desktop",
    "--runtime-root", var successorRoot, "--port", var successorPort, .. var windowArguments] &&
    int.TryParse(predecessor, out var predecessorPid) && predecessorPid > 0 && long.TryParse(creation, out var createdAt) && createdAt > 0)
{
    if ((args[3] == "serve" && windowArguments.Length != 0) ||
        !DebugColdRestart.TryReadWindowArguments(windowArguments, out debugWindow)) return 2;
    try { await DebugColdRestart.WaitForPredecessorAsync(predecessorPid, createdAt); }
    catch (IOException error) { Console.Error.WriteLine(error.Message); return 1; }
    args = [args[3], "--runtime-root", successorRoot, "--port", successorPort];
}

if (OperatingSystem.IsWindows() && (args.Length == 5 || args.Length == 7 && args[5] == "--native-client-pid" &&
     int.TryParse(args[6], out var parsedPid) && parsedPid > 0) &&
    args is [var entry, "--runtime-root", var runtimeRoot, "--port", var portValue, ..] &&
    (entry == "serve" || entry == "desktop" && args.Length == 5) &&
    (portValue == "saved" || int.TryParse(portValue, out var requestedPort) && requestedPort is >= 0 and <= 65535))
{
    try
    {
        int? port = portValue == "saved" ? null : int.Parse(portValue, System.Globalization.CultureInfo.InvariantCulture);
        return await NexusPipeline.Host.Desktop.DesktopStartup.RunAsync(runtimeRoot, port, args.Length == 7 ? int.Parse(args[6]) : null,
            launchDesktop: entry == "desktop", showStartupProgress: interactiveDesktopLaunch, startupLease: null, maintenanceRestart: false, resumeWindow: debugWindow, installationBundle: default);
    }
    catch (Exception exception) when (exception is IOException or System.Text.Json.JsonException or ArgumentException or
        System.ComponentModel.Win32Exception or UnauthorizedAccessException)
    {
        // Keep domain reason codes, never echo arbitrary input/credentials from exception messages.
        var reason = exception.Message.Length is > 0 and <= 160 &&
            exception.Message.All(character => character is >= 'a' and <= 'z' or >= '0' and <= '9' or '_')
                ? exception.Message : exception.GetType().Name;
        var errorCode = exception is System.ComponentModel.Win32Exception native ? native.NativeErrorCode : exception.HResult;
        Console.Error.WriteLine(System.Text.Json.JsonSerializer.Serialize(new
            { kind = "host.startup.failed", reason, errorCode }));
        if (interactiveDesktopLaunch) StartupProgress.ShowFailure(reason, errorCode, runtimeRoot);
        return 1;
    }
}

Console.Error.WriteLine("Usage: --version | control <command> | <serve|desktop> --runtime-root <root> --port <saved|0..65535> [--native-client-pid <trusted-owner>]");
return 2;
