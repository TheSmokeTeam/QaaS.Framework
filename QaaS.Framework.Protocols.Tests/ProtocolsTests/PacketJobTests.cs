using System.Diagnostics;
using QaaS.Framework.Protocols.ConfigurationObjects.Packet;
using QaaS.Framework.Protocols.Protocols.Packet;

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
            if (cancel) peer.Cancel();
            if (!stopped.Wait(TimeSpan.FromSeconds(3))) Assert.Fail("Upload remained blocked.");
        }
        var deadline = cancel ? TimeSpan.FromSeconds(10) : TimeSpan.FromMilliseconds(50);
        Assert.Throws(cancel ? typeof(OperationCanceledException) : typeof(TimeoutException),
            () => PacketCommand.Stage(Write, stopped.Set, deadline, peer.Token));
        Assert.That(stopped.IsSet, Is.True);
    }

    [Test]
    public async Task ClosingChannelAfterUploadRemovesFileWithoutDispatch()
    {
        var directory = Directory.CreateTempSubdirectory("qaas packet ");
        var windows = OperatingSystem.IsWindows();
        var config = new PacketSenderConfig
        {
            OperatingSystem = windows ? PacketOperatingSystem.Windows : PacketOperatingSystem.Linux,
            RemoteTempDirectory = directory.FullName,
            TransmitInterface = "bench's nic",
            TcpreplayPath = "must-not-be-started",
            ReplayRatePacketsPerSecond = 1
        };
        byte[] data = [0, 255, 10, 13, 1];
        var script = PacketProtocolSupport.ReplayCommand(config, data.Length);
        var start = new ProcessStartInfo(windows ? "powershell.exe" : "/bin/sh")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        if (windows)
        {
            foreach (var arg in script.Split(' ').Skip(1)) start.ArgumentList.Add(arg);
        }
        else
        {
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add(script);
        }
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var process = Process.Start(start)!;
        try
        {
            await process.StandardInput.BaseStream.WriteAsync(data, deadline.Token);
            await process.StandardInput.BaseStream.FlushAsync(deadline.Token);
            var signal = new byte[1];
            await process.StandardOutput.BaseStream.ReadExactlyAsync(signal, deadline.Token);
            Assert.That(signal[0], Is.EqualTo((byte)'P'));
            Assert.That(File.ReadAllBytes(directory.GetFiles().Single().FullName), Is.EqualTo(data));
            Assert.That(process.HasExited, Is.False);
            process.StandardInput.Close();
            await process.WaitForExitAsync(deadline.Token);
            Assert.That(directory.GetFiles(), Is.Empty);
            Assert.That(await process.StandardError.ReadToEndAsync(deadline.Token), Does.Not.Contain(config.TcpreplayPath));
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            directory.Delete(recursive: true);
        }
    }
}
