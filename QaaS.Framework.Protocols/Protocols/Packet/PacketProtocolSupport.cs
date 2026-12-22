using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using QaaS.Framework.Protocols.ConfigurationObjects.Packet;
using Renci.SshNet;

namespace QaaS.Framework.Protocols.Protocols.Packet;

internal static class PacketProtocolSupport
{
    internal static SshClient Connect(BasePacketConfig config)
    {
        var auth = new List<AuthenticationMethod>();
        if (!string.IsNullOrWhiteSpace(config.Password))
            auth.Add(new PasswordAuthenticationMethod(config.Username, config.Password));
        if (!string.IsNullOrWhiteSpace(config.PrivateKeyPath))
        {
            var key = string.IsNullOrWhiteSpace(config.PrivateKeyPassphrase)
                ? new PrivateKeyFile(config.PrivateKeyPath)
                : new PrivateKeyFile(config.PrivateKeyPath, config.PrivateKeyPassphrase);
            auth.Add(new PrivateKeyAuthenticationMethod(config.Username, key));
        }

        var timeout = TimeSpan.FromSeconds(config.CommandTimeoutSeconds);
        var client = new SshClient(new ConnectionInfo(config.Host, config.Port, config.Username, auth.ToArray())
        { Timeout = timeout })
        { KeepAliveInterval = timeout };
        try
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrEmpty(home))
                throw new InvalidOperationException("Cannot locate the Runner account's SSH user profile.");
            PacketKnownHosts.Configure(client, Path.Combine(home, ".ssh", "known_hosts"));
            client.Connect();
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    internal static string CaptureCommand(PacketReaderConfig config)
    {
        var windows = config.OperatingSystem == PacketOperatingSystem.Windows;
        string Arg(string value) => windows ? WindowsArgument(value) : Quote(value);
        var args = $"-i {Arg(config.CaptureInterface)} -F pcap -w -";
        if (config.CapturePacketCount is { } count) args += $" -c {count}";
        if (config.CaptureDurationSeconds is { } seconds) args += $" -a duration:{seconds}";
        if (!string.IsNullOrWhiteSpace(config.BpfFilter)) args += $" -f {Arg(config.BpfFilter)}";
        return windows
            ? WindowsJob(config.DumpcapPath, args)
            : LinuxJob($"{Quote(config.DumpcapPath)} {args}");
    }

    // Stage the bytes on the command's stdin before signalling readiness. The same channel
    // carries the dispatch line and stays open as the lifetime of the tool, including over SSH loss.
    internal static string ReplayCommand(PacketSenderConfig config, long bytes)
    {
        var filename = $"qaas-replay-{Guid.NewGuid():N}.pcap";
        var rate = config.ReplayRatePacketsPerSecond is { } pps
            ? $" --pps={pps.ToString(CultureInfo.InvariantCulture)}"
            : string.Empty;
        var shutdown = config.CommandTimeoutSeconds.ToString(CultureInfo.InvariantCulture);
        if (config.OperatingSystem == PacketOperatingSystem.Windows)
        {
            var args = $"--intf1={WindowsArgument(config.TransmitInterface)}{rate}";
            var directory = config.RemoteTempDirectory is { } configuredDirectory
                ? PowerShell(configuredDirectory)
                : "[IO.Path]::GetTempPath()";
            var prepare = $$"""
                $directory = {{directory}}
                $path = [IO.Path]::Combine($directory, {{PowerShell(filename)}})
                [IO.Directory]::CreateDirectory($directory) | Out-Null
                $file = [IO.File]::Open($path, 'CreateNew', 'Write', 'None')
                $owned = $true
                try {
                    $left = {{bytes}}
                    $buffer = New-Object byte[] 65536
                    while ($left -gt 0) {
                        $n = $stdin.Read($buffer, 0, [Math]::Min($left, $buffer.Length))
                        if ($n -le 0) { throw 'Incomplete PCAP upload' }
                        $file.Write($buffer, 0, $n)
                        $left -= $n
                    }
                } finally { $file.Dispose() }
                [Console]::Write('P')
                $line = ''
                while (($ch = $stdin.ReadByte()) -ne 10) {
                    if (($ch -ne 32 -and ($ch -lt 48 -or $ch -gt 57)) -or $line.Length -ge 26) { throw 'Replay cancelled' }
                    $line += [char]$ch
                }
                $values = $line.Split(' ')
                $budget = [long]$values[0]
                $limit = [int]$values[1]
                if ($limit -lt 1) { throw 'Invalid replay limit' }
                """;
            return WindowsJob(config.TcpreplayPath, args, prepare);
        }

        var tempDirectory = config.RemoteTempDirectory ?? "/tmp/qaas";
        var path = tempDirectory.TrimEnd('/') + "/" + filename;
        var setup = $$"""
            umask 077
            mkdir -p -- {{Quote(tempDirectory)}} || exit 1
            path={{Quote(path)}}
            (set -C; : > "$path") || exit 1
            owned=1
            head -c {{bytes}} > "$path" || exit 1
            [ "$(wc -c < "$path")" -eq {{bytes}} ] || exit 1
            printf P
            IFS=' ' read -r budget limit || exit 1
            [[ "$budget" =~ ^[0-9]+$ && "$limit" =~ ^[1-9][0-9]*$ ]] || exit 1
            if ((budget > 0)); then
                printf -v duration '%d.%03d' "$((budget/1000))" "$((budget%1000))"
                timer=(timeout --signal=INT --kill-after={{shutdown}} "$duration")
            fi
            """;
        return LinuxJob("\"${timer[@]}\" " + Quote(config.TcpreplayPath) +
                        $" --limit=\"$limit\" --intf1={Quote(config.TransmitInterface)}{rate} \"$path\"", setup);
    }

    private static string LinuxJob(string command, string prepare = "")
    {
        var script = $$"""
            export LC_ALL=C
            child=
            watcher=
            owned=
            cleanup() {
                if [[ -n "$watcher" ]]; then kill -TERM "$watcher" 2>/dev/null || :; fi
                if [[ -n "$child" ]]; then
                    kill -TERM "$child" 2>/dev/null || :
                    wait "$child" 2>/dev/null || :
                fi
                if [[ -n "$owned" ]]; then rm -f -- "$path" || exit 1; fi
            }
            trap cleanup EXIT
            trap 'exit 125' HUP INT TERM
            {{prepare}}
            {{command}} </dev/null &
            child=$!
            exec 3<&0
            (IFS= read -r _ <&3; kill -TERM "$child" 2>/dev/null) &
            watcher=$!
            wait "$child"
            status=$?
            child=
            exit "$status"
            """;
        return "bash -c " + Quote(script);
    }

    private static string WindowsJob(string program, string arguments, string prepare = "")
    {
        var script = $$"""
            $ErrorActionPreference = 'Stop'
            $stdin = [Console]::OpenStandardInput()
            $budget = 0
            $owned = $false
            $p = $null
            $exitEvent = $null
            try {
                {{prepare}}
                $argsText = {{PowerShell(arguments)}}
                if ($owned) { $argsText = "--limit=$limit " + $argsText + ' "' + $path + '"' }
                if ($budget -gt 0) { $argsText = "--duration=$([Math]::Ceiling($budget / 1000)) " + $argsText }
                $start = New-Object Diagnostics.ProcessStartInfo
                $start.FileName = {{PowerShell(program)}}
                $start.Arguments = $argsText
                $start.UseShellExecute = $false
                $start.RedirectStandardInput = $true
                $p = [Diagnostics.Process]::Start($start)
                $p.StandardInput.Close()
                $watch = [Diagnostics.Stopwatch]::StartNew()
                $stop = $stdin.ReadAsync((New-Object byte[] 1), 0, 1)
                $taskWaitHandle = [IAsyncResult].GetProperty('AsyncWaitHandle')
                if ($p.PSObject.Methods['WaitForExitAsync']) {
                    $exitTask = $p.WaitForExitAsync()
                    $exitHandle = $taskWaitHandle.GetValue($exitTask)
                } else {
                    # Windows PowerShell uses .NET Framework, where the process handle signals exit.
                    $exitEvent = New-Object Threading.ManualResetEvent($false)
                    $exitEvent.SafeWaitHandle = New-Object Microsoft.Win32.SafeHandles.SafeWaitHandle($p.Handle, $false)
                    $exitHandle = $exitEvent
                }
                $signals = [Threading.WaitHandle[]]@($exitHandle, $taskWaitHandle.GetValue($stop))
                while ($true) {
                    $wait = -1
                    if ($budget -gt 0) {
                        $remaining = $budget - $watch.ElapsedMilliseconds
                        if ($remaining -le 0) { exit 124 }
                        $wait = [int][Math]::Min($remaining, [int]::MaxValue)
                    }
                    $signal = [Threading.WaitHandle]::WaitAny($signals, $wait)
                    if ($signal -eq 0) { exit $p.ExitCode }
                    if ($signal -eq 1) { exit 125 }
                }
            } finally {
                if ($p -and !$p.HasExited) { $p.Kill(); $p.WaitForExit() }
                if ($exitEvent) { $exitEvent.Dispose() }
                if ($p) { $p.Dispose() }
                if ($owned) { [IO.File]::Delete($path) }
            }
            """;
        return "powershell.exe -NoProfile -NonInteractive -EncodedCommand " +
               Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
    }

    private static string Quote(string text) => "'" + text.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
    private static string PowerShell(string text) => "'" + text.Replace("'", "''", StringComparison.Ordinal) + "'";

    private static string WindowsArgument(string text) =>
        "\"" + Regex.Replace(text, @"(\\*)(""|\z)", match =>
            new string('\\', match.Groups[1].Length * 2) + (match.Groups[2].Length == 0 ? "" : "\\\"")) + "\"";
}
