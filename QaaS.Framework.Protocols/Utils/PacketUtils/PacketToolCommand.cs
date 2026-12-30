using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using QaaS.Framework.Protocols.ConfigurationObjects.Packet;

namespace QaaS.Framework.Protocols.Utils.PacketUtils;

/// <summary>Launch command and optional length-delimited UTF-8 settings written before binary stdin.</summary>
internal sealed record PacketToolCommand(string Command, byte[] Settings)
{
    /// <summary>Requests classic PCAP on stdout. Count and duration are both enforced by dumpcap.</summary>
    internal static PacketToolCommand Capture(PacketReaderConfig config)
    {
        var windows = config.OperatingSystem == PacketOperatingSystem.Windows;
        string Arg(string value) => windows ? WindowsArgument(value) : Quote(value);
        var args = $"-i {Arg(config.CaptureInterface)} -F pcap -w -";
        if (config.CapturePacketCount is { } count)
            args += $" -c {count}";
        if (config.CaptureDurationSeconds is { } seconds)
            args += $" -a duration:{seconds}";
        if (!string.IsNullOrWhiteSpace(config.BpfFilter))
            args += $" -f {Arg(config.BpfFilter)}";
        return windows
            ? WindowsJob(config.DumpcapPath, args)
            : LinuxJob($"{Quote(config.DumpcapPath)} {args}");
    }

    /// <summary>Stages exactly the announced bytes before accepting a separate replay deadline and frame limit.</summary>
    internal static PacketToolCommand Replay(PacketSenderConfig config, long bytes)
    {
        var filename = $"qaas-replay-{Guid.NewGuid():N}.pcap";
        var rate = config.ReplayRatePacketsPerSecond is { } pps
            ? $" --pps={pps.ToString(CultureInfo.InvariantCulture)}"
            : string.Empty;
        var shutdown = config.CommandTimeoutSeconds.ToString(CultureInfo.InvariantCulture);
        if (config.OperatingSystem == PacketOperatingSystem.Windows)
        {
            var args = $"--intf1={WindowsArgument(config.TransmitInterface)}{rate}";
            return WindowsJob(
                config.TcpreplayPath,
                args,
                bytes,
                config.RemoteTempDirectory,
                filename
            );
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
        return LinuxJob(
            "\"${timer[@]}\" "
                + Quote(config.TcpreplayPath)
                + $" --limit=\"$limit\" --intf1={Quote(config.TransmitInterface)}{rate} \"$path\"",
            setup
        );
    }

    /// <summary>Owns the child and the private staging file until exit or stdin EOF.</summary>
    private static PacketToolCommand LinuxJob(string command, string prepare = "")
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
        return new PacketToolCommand("bash -c " + Quote(script), []);
    }

    /// <summary>Passes values as data, keeping the encoded PowerShell command below the Windows shell limit.</summary>
    private static PacketToolCommand WindowsJob(
        string program,
        string arguments,
        long bytes = 0,
        string? directory = null,
        string? filename = null
    )
    {
        var settings = JsonSerializer.SerializeToUtf8Bytes(
            new
            {
                program,
                arguments,
                bytes,
                directory,
                filename,
            }
        );
        var script = $$"""
            $ErrorActionPreference = 'Stop'
            $stdin = [Console]::OpenStandardInput()
            $b = New-Object byte[] {{settings.Length}}
            for ($i = 0; $i -lt $b.Length; $i += $n) {
                $n = $stdin.Read($b, $i, $b.Length - $i)
                if (!$n) { throw 'Missing job settings' }
            }
            $job = [Text.Encoding]::UTF8.GetString($b) | ConvertFrom-Json
            $budget = 0
            $owned = $false
            $p = $null
            $exitEvent = $null
            try {
                if ($job.bytes) {
                    $directory = $job.directory
                    if (!$directory) { $directory = [IO.Path]::GetTempPath() }
                    $path = [IO.Path]::Combine($directory, $job.filename)
                    [IO.Directory]::CreateDirectory($directory) | Out-Null
                    $file = [IO.File]::Open($path, 'CreateNew', 'Write', 'None')
                    $owned = $true
                    try {
                        $left = [long]$job.bytes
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
                }
                $argsText = $job.arguments
                if ($owned) { $argsText = "--limit=$limit " + $argsText + ' "' + $path + '"' }
                if ($budget -gt 0) { $argsText = "--duration=$([Math]::Ceiling($budget / 1000)) " + $argsText }
                $start = New-Object Diagnostics.ProcessStartInfo
                $start.FileName = $job.program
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
        // Strip indentation only. PowerShell needs the line breaks between statements.
        var compact = string.Join("\n", script.Split('\n', StringSplitOptions.TrimEntries));
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(compact));
        return new PacketToolCommand(
            "powershell.exe -NoProfile -NonInteractive -EncodedCommand " + encoded,
            settings
        );
    }

    private static string Quote(string text) =>
        "'" + text.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    private static string WindowsArgument(string text) =>
        "\""
        + Regex.Replace(text, @"(\\*)(""|\z)", match =>
            new string('\\', match.Groups[1].Length * 2)
            + (match.Groups[2].Length == 0 ? "" : "\\\"")
        )
        + "\"";
}
