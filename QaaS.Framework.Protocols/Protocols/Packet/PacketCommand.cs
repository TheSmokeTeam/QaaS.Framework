using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Renci.SshNet;

namespace QaaS.Framework.Protocols.Protocols.Packet;

/// <summary>One SSH channel, owned by one tool invocation.</summary>
internal sealed class PacketCommand : IDisposable
{
    private readonly SshClient _client;
    private readonly SshCommand _command;
    private readonly IAsyncResult _execution;
    private readonly ILogger _logger;
    internal Stream Input { get; }
    internal Stream Output => _command.OutputStream;
    internal bool Active => !_execution.IsCompleted && _command.ExitStatus == null;

    internal PacketCommand(SshClient client, string script, ILogger logger)
    {
        _client = client;
        _logger = logger;
        _command = client.CreateCommand(script);
        try
        {
            _execution = _command.BeginExecute();
            Input = _command.CreateInputStream();
        }
        catch
        {
            _command.Dispose();
            throw;
        }
    }

    internal void Upload(Stream pcap, TimeSpan timeout, CancellationToken token)
    {
        void Write()
        {
            pcap.Position = 0;
            pcap.CopyTo(Input);
            Input.Flush();
            AwaitOutput(1, timeout, token);
        }

        void Interrupt()
        {
            try { _client.Disconnect(); }
            catch (Exception error) { _logger.LogWarning(error, "Failed to interrupt the packet upload."); }
        }

        Stage(Write, Interrupt, timeout, token);
        if (Output.ReadByte() != 'P' || !Active)
            throw new IOException("tcpreplay staging failed before dispatch.");
    }

    // SSH.NET bounds each write separately. Bound the whole transfer, including a blocked write,
    // by closing the action's private SSH connection when its peer fails or its budget expires.
    internal static void Stage(Action upload, Action interrupt, TimeSpan timeout, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (timeout <= TimeSpan.Zero) throw new TimeoutException("Replay staging deadline expired.");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        stop.CancelAfter(timeout);
        try
        {
            using (stop.Token.Register(interrupt))
            {
                stop.Token.ThrowIfCancellationRequested();
                upload();
            }
            stop.Token.ThrowIfCancellationRequested();
        }
        catch (Exception ex) when (stop.IsCancellationRequested)
        {
            token.ThrowIfCancellationRequested();
            throw new TimeoutException("Timed out staging the replay file over SSH.", ex);
        }
    }

    internal void AwaitOutput(int bytes, TimeSpan timeout, CancellationToken token)
    {
        var timer = Stopwatch.StartNew();
        while (Output.Length < bytes)
        {
            token.ThrowIfCancellationRequested();
            if (_execution.IsCompleted)
            {
                _command.EndExecute(_execution);
                throw new IOException($"Packet tool exited before startup (status {_command.ExitStatus}). {_command.Error}");
            }
            if (timer.Elapsed >= timeout) throw new TimeoutException("Timed out waiting for packet tool startup.");
            _execution.AsyncWaitHandle.WaitOne(10);
        }
    }

    internal (string Output, string Error, int Status) Finish(TimeSpan timeout, CancellationToken token,
        Stream? capture = null)
    {
        var timer = Stopwatch.StartNew();
        while (!_execution.IsCompleted)
        {
            token.ThrowIfCancellationRequested();
            if (timer.Elapsed >= timeout) throw new TimeoutException("Packet tool exceeded its execution timeout.");
            _execution.AsyncWaitHandle.WaitOne(20);
        }
        token.ThrowIfCancellationRequested();
        if (capture != null) Output.CopyTo(capture);
        var output = _command.EndExecute(_execution);
        if (_command.ExitStatus is not { } status)
            throw new IOException($"SSH channel closed without packet tool exit status. {_command.Error}");
        return (output, _command.Error, status);
    }

    public void Dispose()
    {
        try
        {
            // EOF lets both shells terminate only their own child and remove staged replay data.
            Input.Dispose();
            if (!_execution.IsCompleted && !_execution.AsyncWaitHandle.WaitOne(TimeSpan.FromSeconds(3)))
                _command.CancelAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Packet tool shutdown was interrupted.");
        }
        finally
        {
            _command.Dispose();
        }
    }
}
