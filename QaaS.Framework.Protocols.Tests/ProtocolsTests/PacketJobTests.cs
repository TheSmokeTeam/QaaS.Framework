using System.ComponentModel.DataAnnotations;
using System.Diagnostics;
using System.Reflection;
using QaaS.Framework.Configurations;
using QaaS.Framework.Protocols.ConfigurationObjects.Packet;
using QaaS.Framework.Protocols.Utils.PacketUtils;

namespace QaaS.Framework.Protocols.Tests.ProtocolsTests;

[TestFixture]
public class PacketJobTests
{
    [TestCase(false)]
    [TestCase(true)]
    public void StalledUpload_InterruptsWriteOnTimeoutOrPeerCancellation(bool cancel)
    {
        using var stopped = new ManualResetEventSlim();
        using var peer = new CancellationTokenSource();
        void Write()
        {
            if (cancel)
                peer.Cancel();
            if (!stopped.Wait(TimeSpan.FromSeconds(3)))
                Assert.Fail("Upload remained blocked.");
        }
        var deadline = cancel ? TimeSpan.FromSeconds(10) : TimeSpan.FromMilliseconds(50);
        Assert.Throws(cancel ? typeof(OperationCanceledException) : typeof(TimeoutException), () =>
            PacketCommand.Stage(Write, stopped.Set, deadline, peer.Token)
        );
        Assert.That(stopped.IsSet, Is.True);
    }

    private static IEnumerable<string> LocalShells()
    {
        if (OperatingSystem.IsWindows())
            yield return "powershell.exe";
        else
        {
            yield return "/bin/sh";
            if (Environment.GetEnvironmentVariable("QAAS_TEST_PWSH") is { Length: > 0 } pwsh)
                yield return pwsh;
        }
    }

    [TestCaseSource(nameof(LocalShells))]
    public async Task ClosingChannelAfterUploadRemovesFileWithoutDispatch(string shell)
    {
        var directory = Directory.CreateTempSubdirectory("qaas packet's test ");
        var windows = shell != "/bin/sh";
        var config = new PacketSenderConfig
        {
            OperatingSystem = windows ? PacketOperatingSystem.Windows : PacketOperatingSystem.Linux,
            RemoteTempDirectory = directory.FullName,
            TransmitInterface = "bench's nic",
            TcpreplayPath = "must-not-be-started",
            ReplayRatePacketsPerSecond = 1,
        };
        byte[] data = [0, 255, 10, 13, 1];
        var script = PacketToolCommand.Replay(config, data.Length);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var process = Start(shell, script);
        try
        {
            await process.StandardInput.BaseStream.WriteAsync(script.Settings, deadline.Token);
            await process.StandardInput.BaseStream.WriteAsync(data, deadline.Token);
            await process.StandardInput.BaseStream.FlushAsync(deadline.Token);
            var signal = new byte[1];
            await process.StandardOutput.BaseStream.ReadExactlyAsync(signal, deadline.Token);
            Assert.That(signal[0], Is.EqualTo((byte)'P'));
            Assert.That(
                File.ReadAllBytes(directory.GetFiles().Single().FullName),
                Is.EqualTo(data)
            );
            Assert.That(process.HasExited, Is.False);
            process.StandardInput.Close();
            await process.WaitForExitAsync(deadline.Token);
            Assert.That(directory.GetFiles(), Is.Empty);
            Assert.That(
                await process.StandardError.ReadToEndAsync(deadline.Token),
                Does.Not.Contain(config.TcpreplayPath)
            );
        }
        finally
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public void WindowsReplay_LongPathsFitTheDefaultShell()
    {
        var config = new PacketSenderConfig
        {
            OperatingSystem = PacketOperatingSystem.Windows,
            RemoteTempDirectory = @"C:\QA test's files\" + new string('a', 120),
            TransmitInterface = new string('x', 50),
            TcpreplayPath = @"C:\Program Files\" + new string('b', 70) + @"\tcpreplay.exe",
        };
        var script = PacketToolCommand.Replay(config, 12345);
        Assert.That(script.Command.Length, Is.LessThan(8191));
        using var job = System.Text.Json.JsonDocument.Parse(script.Settings);
        Assert.That(
            job.RootElement.GetProperty("directory").GetString(),
            Is.EqualTo(config.RemoteTempDirectory)
        );
        Assert.That(
            job.RootElement.GetProperty("program").GetString(),
            Is.EqualTo(config.TcpreplayPath)
        );
    }

    [Test]
    public void CommandBuilder_UsesOsSpecificQuotingAndReadiness()
    {
        var linux = new PacketReaderConfig
        {
            Host = "bench",
            Username = "qaas",
            Password = "secret",
            CaptureInterface = "eth 0",
            CapturePacketCount = 2,
            BpfFilter = "tcp port 80",
        };
        var windows = linux with { OperatingSystem = PacketOperatingSystem.Windows };

        var linuxCommand = PacketToolCommand.Capture(linux);
        var windowsCommand = PacketToolCommand.Capture(windows);
        var script = System.Text.Encoding.Unicode.GetString(
            Convert.FromBase64String(windowsCommand.Command.Split(' ').Last())
        );
        Assert.That(linuxCommand.Command, Does.Contain("-F pcap -w -"));
        Assert.That(linuxCommand.Command, Does.Contain("tcp port 80"));
        Assert.That(linuxCommand.Command, Does.Not.Contain("Capturing on"));
        var settings = System.Text.Encoding.UTF8.GetString(windowsCommand.Settings);
        Assert.That(settings, Does.Contain("tcp port 80"));
        Assert.That(settings, Does.Contain("eth 0"));
        Assert.That(script, Does.Not.Contain("Capturing on"));
        Assert.That(script, Does.Contain("HasExited"));
    }

    [Test]
    public void TimedReplay_UsesAnOrderlyPacketLimitBeforeTheDeadline()
    {
        var config = new PacketSenderConfig
        {
            ReplayRatePacketsPerSecond = 10,
            ReplayDurationSeconds = 3,
        };
        var linux = PacketToolCommand.Replay(config, 123);
        var windows = PacketToolCommand.Replay(
            config with
            {
                OperatingSystem = PacketOperatingSystem.Windows,
            },
            123
        );
        var powershell = System.Text.Encoding.Unicode.GetString(
            Convert.FromBase64String(windows.Command.Split(' ').Last())
        );
        Assert.That(linux.Command, Does.Contain("--limit="));
        Assert.That(powershell, Does.Contain("--limit="));
    }

    [Test]
    public void Sender_UsesRecordedTimingAndDefaultToolPathsWhenOmitted()
    {
        var config = new PacketSenderConfig
        {
            Host = "bench",
            Username = "qaas",
            Password = "secret",
            TransmitInterface = "eth0",
        };
        var errors = new List<ValidationResult>();
        Assert.That(ValidationUtils.TryValidateObjectRecursive(config, errors), Is.True);
        Assert.That(errors, Is.Empty);
        foreach (
            var name in new[] { nameof(config.RemoteTempDirectory), nameof(config.TcpreplayPath) }
        )
            Assert.That(
                typeof(PacketSenderConfig)
                    .GetProperty(name)!
                    .IsDefined(typeof(RequiredAttribute), true),
                Is.False
            );
        var linux = PacketToolCommand.Replay(config, 123);
        Assert.That(linux.Command, Does.Not.Contain("--pps"));
        Assert.That(linux.Command, Does.Contain("/tmp/qaas"));
        var windowsCommand = PacketToolCommand.Replay(
            config with
            {
                OperatingSystem = PacketOperatingSystem.Windows,
            },
            123
        );
        var script = System.Text.Encoding.Unicode.GetString(
            Convert.FromBase64String(windowsCommand.Command.Split(' ').Last())
        );
        Assert.That(
            System.Text.Encoding.UTF8.GetString(windowsCommand.Settings),
            Does.Not.Contain("--pps")
        );
        Assert.That(script, Does.Contain("[IO.Path]::GetTempPath()"));
    }

    private static IEnumerable<TestCaseData> LocalToolCases()
    {
        if (OperatingSystem.IsWindows())
            yield break;
        foreach (var shell in LocalShells())
        foreach (var replay in new[] { true, false })
            yield return new TestCaseData(shell, replay);
    }

    [TestCaseSource(nameof(LocalToolCases))]
    public async Task ActiveTool_ChannelEofStopsOwnedChildAndRemovesOnlyItsStagingFile(
        string shell,
        bool replay
    )
    {
        if (OperatingSystem.IsWindows())
            return;
        var directory = Directory.CreateTempSubdirectory(
            "qaas test's long path " + new string('z', 80)
        );
        var tool = Path.Combine(directory.FullName, "fake packet tool");
        await File.WriteAllTextAsync(tool, "#!/bin/sh\necho $$\nexec sleep 30\n");
        File.SetUnixFileMode(
            tool,
            UnixFileMode.UserExecute | UnixFileMode.UserRead | UnixFileMode.UserWrite
        );
        var os = shell == "/bin/sh" ? PacketOperatingSystem.Linux : PacketOperatingSystem.Windows;
        var script = replay
            ? PacketToolCommand.Replay(
                new PacketSenderConfig
                {
                    OperatingSystem = os,
                    TcpreplayPath = tool,
                    RemoteTempDirectory = directory.FullName,
                    TransmitInterface = "test nic's 1",
                },
                4
            )
            : PacketToolCommand.Capture(
                new PacketReaderConfig
                {
                    OperatingSystem = os,
                    DumpcapPath = tool,
                    CaptureInterface = "test nic's 2",
                    CapturePacketCount = 1,
                }
            );
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var process = Start(shell, script);
        try
        {
            var input = process.StandardInput.BaseStream;
            await input.WriteAsync(script.Settings, deadline.Token);
            if (replay)
            {
                await input.WriteAsync(new byte[] { 0, 13, 10, 255 }, deadline.Token);
                await input.FlushAsync(deadline.Token);
                var ready = new byte[1];
                await process.StandardOutput.BaseStream.ReadExactlyAsync(ready, deadline.Token);
                Assert.That(ready[0], Is.EqualTo((byte)'P'));
                Assert.That(directory.GetFiles("*.pcap"), Has.Length.EqualTo(1));
                await input.WriteAsync("0 1\n"u8.ToArray(), deadline.Token);
            }
            await input.FlushAsync(deadline.Token);
            var pid = await process.StandardOutput.ReadLineAsync(deadline.Token);
            if (pid == null)
                Assert.Fail(await process.StandardError.ReadToEndAsync(deadline.Token));
            using var child = Process.GetProcessById(int.Parse(pid!));
            Assert.That(child.HasExited, Is.False);
            process.StandardInput.Close();
            await process.WaitForExitAsync(deadline.Token);
            await child.WaitForExitAsync(deadline.Token);
            Assert.That(directory.GetFiles("*.pcap"), Is.Empty);
            Assert.That(File.Exists(tool), Is.True);
        }
        finally
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            directory.Delete(recursive: true);
        }
    }

    private static Process Start(string shell, PacketToolCommand script)
    {
        var start = new ProcessStartInfo(shell)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        if (shell != "/bin/sh")
        {
            foreach (var arg in script.Command.Split(' ').Skip(1))
                start.ArgumentList.Add(arg);
        }
        else
        {
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add(script.Command);
        }
        return Process.Start(start)!;
    }
}
