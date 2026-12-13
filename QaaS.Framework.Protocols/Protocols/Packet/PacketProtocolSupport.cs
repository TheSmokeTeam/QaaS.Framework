using System.Globalization;
using System.Text;
using QaaS.Framework.Protocols.ConfigurationObjects.Packet;
using Renci.SshNet;

namespace QaaS.Framework.Protocols.Protocols.Packet;

internal static class PacketProtocolSupport
{
    public static SshCommand RunCommand(
        SshClient client,
        PacketBenchConfig configuration,
        string commandText,
        TimeSpan? timeout = null)
    {
        var command = client.CreateCommand(commandText);
        command.CommandTimeout = timeout ?? TimeSpan.FromSeconds(configuration.CommandTimeoutSeconds);
        command.Execute();
        return command;
    }

    public static ConnectionInfo CreateConnection(PacketBenchConfig configuration)
    {
        var authenticationMethods = new List<AuthenticationMethod>();

        if (!string.IsNullOrWhiteSpace(configuration.Password))
            authenticationMethods.Add(new PasswordAuthenticationMethod(configuration.Username, configuration.Password));

        if (!string.IsNullOrWhiteSpace(configuration.PrivateKeyPath))
        {
            var keyFile = string.IsNullOrWhiteSpace(configuration.PrivateKeyPassphrase)
                ? new PrivateKeyFile(configuration.PrivateKeyPath)
                : new PrivateKeyFile(configuration.PrivateKeyPath, configuration.PrivateKeyPassphrase);
            authenticationMethods.Add(new PrivateKeyAuthenticationMethod(configuration.Username, keyFile));
        }

        if (authenticationMethods.Count == 0)
            throw new ArgumentException(
                "Configure Password or PrivateKeyPath for the remote bench SSH connection.",
                nameof(configuration));

        return new ConnectionInfo(
            configuration.Host,
            configuration.Port,
            configuration.Username,
            authenticationMethods.ToArray());
    }

    public static string BuildReplayCommand(PacketSenderConfig configuration, string pcapPath) =>
        configuration.OperatingSystem == PacketOperatingSystem.Windows
            ? $"& {QuotePowerShell(configuration.TcpreplayPath)} --intf1={QuotePowerShell(configuration.TransmitInterface)} --pps={configuration.ReplayRatePacketsPerSecond.ToString(CultureInfo.InvariantCulture)} {QuotePowerShell(pcapPath)}"
            : $"{QuoteBash(configuration.TcpreplayPath)} --intf1={QuoteBash(configuration.TransmitInterface)} --pps={configuration.ReplayRatePacketsPerSecond.ToString(CultureInfo.InvariantCulture)} {QuoteBash(pcapPath)}";

    public static string BuildEnsureDirectoryCommand(PacketBenchConfig configuration) =>
        configuration.OperatingSystem == PacketOperatingSystem.Windows
            ? $"New-Item -ItemType Directory -Force {QuotePowerShell(configuration.RemoteTempDirectory)} | Out-Null"
            : $"mkdir -p {QuoteBash(configuration.RemoteTempDirectory)}";

    public static string BuildCaptureStartCommand(PacketReaderConfig configuration, string capturePath, string pidPath, string outputPath, string errorPath)
    {
        var arguments = BuildDumpcapArguments(configuration, capturePath);
        return configuration.OperatingSystem == PacketOperatingSystem.Windows
            ? BuildWindowsCaptureStart(configuration, arguments, pidPath, outputPath, errorPath)
            : BuildLinuxCaptureStart(configuration, arguments, pidPath, outputPath, errorPath);
    }

    public static string BuildCaptureWaitCommand(PacketReaderConfig configuration, string pidPath, string errorPath, TimeSpan timeout)
    {
        var timeoutMilliseconds = Math.Max(1000, (int)Math.Ceiling(timeout.TotalMilliseconds));
        return configuration.OperatingSystem == PacketOperatingSystem.Windows
            ? $"$deadline=(Get-Date).AddMilliseconds({timeoutMilliseconds}); while ((Get-Date) -lt $deadline) {{ $p=Get-Process -Id (Get-Content -Raw {QuotePowerShell(pidPath)}) -ErrorAction SilentlyContinue; if ($null -eq $p) {{ exit 0 }}; Start-Sleep -Milliseconds 100 }}; Get-Content -ErrorAction SilentlyContinue {QuotePowerShell(errorPath)}; exit 124"
            : $"deadline=$(($(date +%s%3N)+{timeoutMilliseconds})); while kill -0 $(cat {QuoteBash(pidPath)}) 2>/dev/null; do [ $(date +%s%3N) -ge $deadline ] && {{ cat {QuoteBash(errorPath)} >&2; exit 124; }}; sleep 0.1; done; exit 0";
    }

    public static string BuildCaptureStopCommand(PacketBenchConfig configuration, string pidPath) =>
        configuration.OperatingSystem == PacketOperatingSystem.Windows
            ? $"$capturePid=Get-Content -Raw {QuotePowerShell(pidPath)} -ErrorAction SilentlyContinue; if ($capturePid) {{ Stop-Process -Id $capturePid -Force -ErrorAction SilentlyContinue }}"
            : $"if [ -f {QuoteBash(pidPath)} ]; then kill $(cat {QuoteBash(pidPath)}) 2>/dev/null || true; fi";

    public static string BuildDeleteCommand(PacketBenchConfig configuration, params string[] paths) =>
        configuration.OperatingSystem == PacketOperatingSystem.Windows
            ? $"Remove-Item -Force -ErrorAction SilentlyContinue {string.Join(",", paths.Select(QuotePowerShell))}"
            : $"rm -f {string.Join(" ", paths.Select(QuoteBash))}";

    public static string QuoteBash(string value) => $"'{value.Replace("'", "'\\''", StringComparison.Ordinal)}'";

    public static string QuotePowerShell(string value) => $"'{value.Replace("'", "''", StringComparison.Ordinal)}'";

    private static string BuildDumpcapArguments(PacketReaderConfig configuration, string capturePath)
    {
        var builder = new StringBuilder();
        builder.Append("-i ").Append(Quote(configuration, configuration.CaptureInterface));
        builder.Append(" -F pcap -w ").Append(Quote(configuration, capturePath));
        if (configuration.CapturePacketCount is { } count)
            builder.Append(" -c ").Append(count.ToString(CultureInfo.InvariantCulture));
        if (configuration.CaptureDurationSeconds is { } seconds)
            builder.Append(" -a duration:").Append(seconds.ToString(CultureInfo.InvariantCulture));
        if (!string.IsNullOrWhiteSpace(configuration.BpfFilter))
            builder.Append(" -f ").Append(Quote(configuration, configuration.BpfFilter));
        return builder.ToString();
    }

    private static string BuildLinuxCaptureStart(PacketReaderConfig configuration, string arguments, string pidPath, string outputPath, string errorPath) =>
        $"mkdir -p {QuoteBash(configuration.RemoteTempDirectory)} && rm -f {QuoteBash(pidPath)} {QuoteBash(outputPath)} {QuoteBash(errorPath)} && nohup {QuoteBash(configuration.DumpcapPath)} {arguments} >{QuoteBash(outputPath)} 2>{QuoteBash(errorPath)} < /dev/null & echo $! > {QuoteBash(pidPath)}; for i in $(seq 1 {configuration.CommandTimeoutSeconds * 10}); do grep -q 'Capturing on' {QuoteBash(outputPath)} 2>/dev/null && exit 0; grep -q 'Capturing on' {QuoteBash(errorPath)} 2>/dev/null && exit 0; kill -0 $(cat {QuoteBash(pidPath)}) 2>/dev/null || {{ cat {QuoteBash(errorPath)} >&2; exit 1; }}; sleep 0.1; done; cat {QuoteBash(errorPath)} >&2; exit 124";

    private static string BuildWindowsCaptureStart(PacketReaderConfig configuration, string arguments, string pidPath, string outputPath, string errorPath)
    {
        var argumentList = arguments.Replace("'", "''", StringComparison.Ordinal);
        return $"New-Item -ItemType Directory -Force {QuotePowerShell(configuration.RemoteTempDirectory)} | Out-Null; Remove-Item -Force -ErrorAction SilentlyContinue {QuotePowerShell(pidPath)}, {QuotePowerShell(outputPath)}, {QuotePowerShell(errorPath)}; $p=Start-Process -FilePath {QuotePowerShell(configuration.DumpcapPath)} -ArgumentList '{argumentList}' -RedirectStandardOutput {QuotePowerShell(outputPath)} -RedirectStandardError {QuotePowerShell(errorPath)} -PassThru; $p.Id | Set-Content {QuotePowerShell(pidPath)}; $deadline=(Get-Date).AddSeconds({configuration.CommandTimeoutSeconds}); while ((Get-Date) -lt $deadline) {{ if (Select-String -Path {QuotePowerShell(outputPath)},{QuotePowerShell(errorPath)} -Pattern 'Capturing on' -Quiet -ErrorAction SilentlyContinue) {{ exit 0 }}; if ($p.HasExited) {{ Get-Content -ErrorAction SilentlyContinue {QuotePowerShell(errorPath)}; exit 1 }}; Start-Sleep -Milliseconds 100 }}; Get-Content -ErrorAction SilentlyContinue {QuotePowerShell(errorPath)}; exit 124";
    }

    private static string Quote(PacketReaderConfig configuration, string value) =>
        configuration.OperatingSystem == PacketOperatingSystem.Windows
            ? QuotePowerShell(value)
            : QuoteBash(value);
}
