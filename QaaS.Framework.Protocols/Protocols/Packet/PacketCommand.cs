using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Renci.SshNet;

namespace QaaS.Framework.Protocols.Protocols.Packet;

/// <summary>One SSH channel, owned by one tool invocation.</summary>
internal sealed class PacketCommand : IDisposable
{
    private readonly SshClient _client;
    private readonly SshCommand _command;
    private readonly Task _execution;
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
            _execution = _command.ExecuteAsync();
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
        var response = new byte[1];
        void Write()
        {
            pcap.Position = 0;
            pcap.CopyTo(Input);
            Input.Flush();
            ReadStartup(response, timeout, token);
        }

        void Interrupt()
        {
            try { _client.Disconnect(); }
            catch (Exception error) { _logger.LogWarning(error, "Failed to interrupt the packet upload."); }
        }

        Stage(Write, Interrupt, timeout, token);
        if (response[0] != 'P' || !Active)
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

    internal void ReadStartup(byte[] buffer, TimeSpan timeout, CancellationToken token)
    {
        // Closing the SSH command also closes its output stream, releasing the pending read.
        var read = Output.ReadAtLeastAsync(buffer, buffer.Length, false, token).AsTask();
        if (read.WaitAsync(timeout, token).GetAwaiter().GetResult() == buffer.Length)
            return;

        _execution.GetAwaiter().GetResult();
        throw new IOException($"Packet tool exited before startup (status {_command.ExitStatus}). {_command.Error}");
    }

    internal (string Output, string Error, int Status) Finish(TimeSpan timeout, CancellationToken token,
        Stream? capture = null)
    {
        var timer = Stopwatch.StartNew();
        var completed = ((IAsyncResult)_execution).AsyncWaitHandle;
        WaitHandle[] signals = [completed, token.WaitHandle];
        while (!_execution.IsCompleted)
        {
            token.ThrowIfCancellationRequested();
            var remaining = timeout - timer.Elapsed;
            if (remaining <= TimeSpan.Zero)
                throw new TimeoutException("Packet tool exceeded its execution timeout.");
            WaitHandle.WaitAny(signals, (int)Math.Min(int.MaxValue, Math.Ceiling(remaining.TotalMilliseconds)));
        }
        token.ThrowIfCancellationRequested();
        _execution.GetAwaiter().GetResult();
        if (capture != null) Output.CopyTo(capture);
        if (_command.ExitStatus is not { } status)
            throw new IOException($"SSH channel closed without packet tool exit status. {_command.Error}");
        return (_command.Result, _command.Error, status);
    }

    public void Dispose()
    {
        try
        {
            // EOF lets both shells terminate only their own child and remove staged replay data.
            Input.Dispose();
            if (!_execution.IsCompleted && !((IAsyncResult)_execution).AsyncWaitHandle.WaitOne(_client.ConnectionInfo.Timeout))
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
