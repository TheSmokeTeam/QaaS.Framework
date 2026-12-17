using System.Globalization;
using QaaS.Framework.Protocols.ConfigurationObjects.Packet;

namespace QaaS.Framework.Protocols.Protocols.Packet;

/// <summary>Builds shell commands used to manage packet capture and replay on a remote bench.</summary>
internal static class PacketRemoteCommands
{
    /// <summary>Builds the command that replays a pcap file through tcpreplay.</summary>
    public static string BuildReplayCommand(
        PacketSenderConfig configuration,
        string pcapPath,
        bool pauseBeforeReplay = false)
    {
        var replayCommand = configuration.OperatingSystem == PacketOperatingSystem.Windows
            ? $"& {QuotePowerShell(configuration.TcpreplayPath)} {BuildReplayArguments(configuration, pcapPath, QuotePowerShell)}"
            : $"{QuoteBash(configuration.TcpreplayPath)} {BuildReplayArguments(configuration, pcapPath, QuoteBash)}";

        if (!pauseBeforeReplay || configuration.BurstPauseMs == 0)
            return replayCommand;

        return configuration.OperatingSystem == PacketOperatingSystem.Windows
            ? $"Start-Sleep -Milliseconds {configuration.BurstPauseMs.ToString(CultureInfo.InvariantCulture)}; {replayCommand}"
            : $"sleep {(configuration.BurstPauseMs / 1000d).ToString("0.###", CultureInfo.InvariantCulture)}; {replayCommand}";
    }

    /// <summary>Builds the command that creates the remote temporary directory.</summary>
    public static string BuildEnsureDirectoryCommand(PacketBenchConfig configuration) =>
        configuration.OperatingSystem == PacketOperatingSystem.Windows
            ? $"New-Item -ItemType Directory -Force {QuotePowerShell(configuration.RemoteTempDirectory)} | Out-Null"
            : $"mkdir -p {QuoteBash(configuration.RemoteTempDirectory)}";

    /// <summary>Builds the command that starts dumpcap and waits for capture readiness.</summary>
    public static string BuildCaptureStartCommand(
        PacketReaderConfig configuration,
        string capturePath,
        string pidPath,
        string outputPath,
        string errorPath)
    {
        var arguments = BuildDumpcapArguments(configuration, capturePath);
        return configuration.OperatingSystem == PacketOperatingSystem.Windows
            ? BuildWindowsCaptureStart(configuration, arguments, pidPath, outputPath, errorPath)
            : BuildLinuxCaptureStart(configuration, arguments, pidPath, outputPath, errorPath);
    }

    /// <summary>Builds the command that waits for dumpcap to finish or reach the timeout.</summary>
    public static string BuildCaptureWaitCommand(
        PacketReaderConfig configuration,
        string pidPath,
        string errorPath,
        TimeSpan timeout)
    {
        var timeoutMilliseconds = (int)Math.Clamp(Math.Ceiling(timeout.TotalMilliseconds), 1000, int.MaxValue);
        return configuration.OperatingSystem == PacketOperatingSystem.Windows
            ? BuildWindowsCaptureWaitCommand(pidPath, errorPath, timeoutMilliseconds)
            : BuildLinuxCaptureWaitCommand(pidPath, errorPath, timeoutMilliseconds);
    }

    /// <summary>Builds the command that stops an active dumpcap process.</summary>
    public static string BuildCaptureStopCommand(PacketBenchConfig configuration, string pidPath) =>
        configuration.OperatingSystem == PacketOperatingSystem.Windows
            ? BuildWindowsCaptureStopCommand(pidPath)
            : BuildLinuxCaptureStopCommand(pidPath);

    /// <summary>Builds the command that removes temporary packet files from the remote bench.</summary>
    public static string BuildDeleteCommand(PacketBenchConfig configuration, params string[] paths) =>
        configuration.OperatingSystem == PacketOperatingSystem.Windows
            ? $"Remove-Item -Force -ErrorAction SilentlyContinue {string.Join(",", paths.Select(QuotePowerShell))}"
            : $"rm -f {string.Join(" ", paths.Select(QuoteBash))}";

    /// <summary>Quotes a value for use as a Bash shell argument.</summary>
    public static string QuoteBash(string value) => $"'{value.Replace("'", "'\\''", StringComparison.Ordinal)}'";

    /// <summary>Quotes a value for use as a PowerShell argument.</summary>
    public static string QuotePowerShell(string value) => $"'{value.Replace("'", "''", StringComparison.Ordinal)}'";

    private static string BuildDumpcapArguments(PacketReaderConfig configuration, string capturePath)
    {
        var arguments = new List<string>
        {
            "-i", QuoteFor(configuration.OperatingSystem, configuration.CaptureInterface),
            "-F", "pcap",
            "-w", QuoteFor(configuration.OperatingSystem, capturePath)
        };

        if (configuration.CapturePacketCount is { } count)
            arguments.AddRange(["-c", count.ToString(CultureInfo.InvariantCulture)]);
        if (configuration.CaptureDurationSeconds is { } seconds)
            arguments.AddRange(["-a", $"duration:{seconds.ToString(CultureInfo.InvariantCulture)}"]);
        if (!string.IsNullOrWhiteSpace(configuration.BpfFilter))
            arguments.AddRange(["-f", QuoteFor(configuration.OperatingSystem, configuration.BpfFilter)]);
        return string.Join(' ', arguments);
    }

    private static string BuildLinuxCaptureStart(PacketReaderConfig configuration, string arguments, string pidPath, string outputPath, string errorPath)
    {
        var remoteDirectory = QuoteBash(configuration.RemoteTempDirectory);
        var pid = QuoteBash(pidPath);
        var output = QuoteBash(outputPath);
        var error = QuoteBash(errorPath);
        var dumpcap = QuoteBash(configuration.DumpcapPath);
        var startupAttempts = configuration.CommandTimeoutSeconds * 10;

        return $"mkdir -p {remoteDirectory} && rm -f {pid} {output} {error} && " +
               $"nohup {dumpcap} {arguments} >{output} 2>{error} < /dev/null & echo $! > {pid}; " +
               $"for i in $(seq 1 {startupAttempts}); do " +
               $"grep -q 'Capturing on' {output} 2>/dev/null && exit 0; " +
               $"grep -q 'Capturing on' {error} 2>/dev/null && exit 0; " +
               $"kill -0 $(cat {pid}) 2>/dev/null || {{ cat {error} >&2; exit 1; }}; " +
               $"sleep 0.1; done; cat {error} >&2; exit 124";
    }

    private static string BuildWindowsCaptureStart(PacketReaderConfig configuration, string arguments, string pidPath, string outputPath, string errorPath)
    {
        var argumentList = QuotePowerShell(arguments);
        var remoteDirectory = QuotePowerShell(configuration.RemoteTempDirectory);
        var pid = QuotePowerShell(pidPath);
        var output = QuotePowerShell(outputPath);
        var error = QuotePowerShell(errorPath);
        var dumpcap = QuotePowerShell(configuration.DumpcapPath);

        return $"New-Item -ItemType Directory -Force {remoteDirectory} | Out-Null; " +
               $"Remove-Item -Force -ErrorAction SilentlyContinue {pid}, {output}, {error}; " +
               $"$p=Start-Process -FilePath {dumpcap} -ArgumentList {argumentList} " +
               $"-RedirectStandardOutput {output} -RedirectStandardError {error} -PassThru; " +
               $"$p.Id | Set-Content {pid}; " +
               $"$deadline=(Get-Date).AddSeconds({configuration.CommandTimeoutSeconds}); " +
               $"while ((Get-Date) -lt $deadline) {{ " +
               $"if (Select-String -Path {output},{error} -Pattern 'Capturing on' -Quiet -ErrorAction SilentlyContinue) {{ exit 0 }}; " +
               $"if ($p.HasExited) {{ Get-Content -ErrorAction SilentlyContinue {error}; exit 1 }}; " +
               $"Start-Sleep -Milliseconds 100 }}; " +
               $"Get-Content -ErrorAction SilentlyContinue {error}; exit 124";
    }

    private static string BuildReplayArguments(PacketSenderConfig configuration, string pcapPath, Func<string, string> quote) =>
        $"--intf1={quote(configuration.TransmitInterface)} " +
        $"--pps={configuration.ReplayRatePacketsPerSecond.ToString(CultureInfo.InvariantCulture)} " +
        quote(pcapPath);

    private static string BuildWindowsCaptureWaitCommand(string pidPath, string errorPath, int timeoutMilliseconds) =>
        $"$deadline=(Get-Date).AddMilliseconds({timeoutMilliseconds}); " +
        $"while ((Get-Date) -lt $deadline) {{ " +
        $"$p=Get-Process -Id (Get-Content -Raw {QuotePowerShell(pidPath)}) -ErrorAction SilentlyContinue; " +
        "if ($null -eq $p) { exit 0 }; Start-Sleep -Milliseconds 100 }; " +
        $"Get-Content -ErrorAction SilentlyContinue {QuotePowerShell(errorPath)}; exit 124";

    private static string BuildLinuxCaptureWaitCommand(string pidPath, string errorPath, int timeoutMilliseconds) =>
        $"deadline=$(($(date +%s%3N)+{timeoutMilliseconds})); " +
        $"while kill -0 $(cat {QuoteBash(pidPath)}) 2>/dev/null; do " +
        $"[ $(date +%s%3N) -ge $deadline ] && {{ cat {QuoteBash(errorPath)} >&2; exit 124; }}; " +
        "sleep 0.1; done; exit 0";

    private static string BuildWindowsCaptureStopCommand(string pidPath) =>
        $"$capturePid=Get-Content -Raw {QuotePowerShell(pidPath)} -ErrorAction SilentlyContinue; " +
        "if ($capturePid) { Stop-Process -Id $capturePid -Force -ErrorAction SilentlyContinue }";

    private static string BuildLinuxCaptureStopCommand(string pidPath) =>
        $"if [ -f {QuoteBash(pidPath)} ]; then " +
        $"kill $(cat {QuoteBash(pidPath)}) 2>/dev/null || true; fi";

    private static string QuoteFor(PacketOperatingSystem operatingSystem, string value) =>
        operatingSystem == PacketOperatingSystem.Windows
            ? QuotePowerShell(value)
            : QuoteBash(value);
}
