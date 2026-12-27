using System.Diagnostics;
using System.Runtime.ExceptionServices;
using Microsoft.Extensions.Logging;
using Renci.SshNet;

namespace QaaS.Framework.Protocols.Utils.PacketUtils;

/// <summary>Owns a single SSH command. The action owns the underlying connection.</summary>
internal sealed class PacketCommand : IPacketCommand
{
    private readonly SshClient _client;
    private readonly SshCommand _command;
    private readonly Task _execution;
    private readonly ILogger _logger;
    public Stream Input { get; }
    public Stream Output => _command.OutputStream;
    public bool Active => !_execution.IsCompleted && _command.ExitStatus == null;

    /// <summary>Starts one remote tool and writes any settings before handing the streams to the action.</summary>
    internal PacketCommand(
        SshClient client,
        PacketToolCommand tool,
        ILogger logger,
        CancellationToken token
    )
    {
        _client = client;
        _logger = logger;
        _command = client.CreateCommand(tool.Command);
        try
        {
            _execution = _command.ExecuteAsync();
            // A channel can fail after the caller has already timed out or abandoned its iterator.
            _ = _execution.ContinueWith(
                t => logger.LogDebug(t.Exception, "Packet channel failed."),
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted,
                TaskScheduler.Default
            );
            Input = _command.CreateInputStream();
            if (tool.Settings.Length > 0)
                Stage(
                    () =>
                    {
                        Input.Write(tool.Settings);
                        Input.Flush();
                    },
                    Interrupt,
                    client.ConnectionInfo.Timeout,
                    token
                );
        }
        catch
        {
            _command.Dispose();
            throw;
        }
    }

    /// <summary>Unblocks the SSH.NET pipe while keeping stdin available for orderly shutdown.</summary>
    public void InterruptRead() => Output.Dispose();

    /// <summary>Interrupts a transfer that may be blocked writing to SSH.</summary>
    public void Interrupt()
    {
        try
        {
            _client.Disconnect();
        }
        catch (Exception error)
        {
            _logger.LogWarning(error, "Failed to interrupt the packet channel.");
        }
    }

    /// <summary>Bounds a complete transfer, including fragmented reads, with one deadline.</summary>
    internal static void Stage(
        Action transfer,
        Action interrupt,
        TimeSpan timeout,
        CancellationToken token
    )
    {
        token.ThrowIfCancellationRequested();
        if (timeout <= TimeSpan.Zero)
            throw new TimeoutException("Packet transfer deadline expired.");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        stop.CancelAfter(timeout);
        try
        {
            using (stop.Token.Register(interrupt))
            {
                stop.Token.ThrowIfCancellationRequested();
                transfer();
            }
            stop.Token.ThrowIfCancellationRequested();
        }
        catch (Exception ex) when (stop.IsCancellationRequested)
        {
            token.ThrowIfCancellationRequested();
            throw new TimeoutException("The packet operation exceeded its timeout.", ex);
        }
    }

    /// <summary>Checks channel completion and the remote exit code within the remaining tool budget.</summary>
    public (string Output, string Error, int Status) Finish(
        TimeSpan timeout,
        CancellationToken token,
        bool readOutput = false
    )
    {
        var timer = Stopwatch.StartNew();
        WaitHandle[] signals = [((IAsyncResult)_execution).AsyncWaitHandle, token.WaitHandle];
        while (!_execution.IsCompleted)
        {
            token.ThrowIfCancellationRequested();
            var remaining = timeout - timer.Elapsed;
            if (remaining <= TimeSpan.Zero)
                throw new TimeoutException("Packet tool exceeded its execution timeout.");
            WaitHandle.WaitAny(
                signals,
                (int)Math.Min(int.MaxValue, Math.Ceiling(remaining.TotalMilliseconds))
            );
        }
        token.ThrowIfCancellationRequested();
        if (_execution.Exception is { } failure)
            ExceptionDispatchInfo.Capture(failure.GetBaseException()).Throw();
        if (_execution.IsCanceled)
            throw new IOException("The SSH command was cancelled.");
        if (_command.ExitStatus is not { } status)
            throw new IOException(
                $"SSH channel closed without packet tool exit status. {_command.Error}"
            );
        return (readOutput ? _command.Result : string.Empty, _command.Error, status);
    }

    /// <summary>Signals EOF before forcing cancellation. Cleanup must preserve an earlier transfer error.</summary>
    public void Dispose()
    {
        try
        {
            Input.Dispose();
            if (
                !_execution.IsCompleted
                && !((IAsyncResult)_execution).AsyncWaitHandle.WaitOne(
                    _client.ConnectionInfo.Timeout
                )
            )
                _command.CancelAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Packet tool shutdown was interrupted.");
        }
        try
        {
            _command.Dispose();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to dispose the packet channel.");
        }
    }
}
