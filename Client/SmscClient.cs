using JamaaTech.Smpp.Net.Lib;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Collections.Generic;
using JamaaTech.Smpp.Net.Lib.Protocol;
using System.Threading;
using System;
using System.Threading.Tasks;

namespace Elyfe.Smpp.Client;

public class SmscClient : ISmscClient
{
    private readonly ILogger<SmscClient> _logger;
    private readonly SmscOptions _options;
    private SmppClientSession? _session;
    private Timer? _reconnectTimer;
    private volatile SmppConnectionState _connectionState;
    private long _generation;
    private bool _disposed;
    private readonly Lock _syncRoot = new();
    private readonly Queue<SmppConnectionStateChangedEventArgs> _stateChanges = new();
    private bool _notifying;

    public SmppConnectionState ConnectionState => _connectionState;

    public event EventHandler<SmppConnectionStateChangedEventArgs>? ConnectionStateChanged;
    public event EventHandler<DeliverSmEventArgs>? DeliverSmReceived;

    public SmscClient(ILogger<SmscClient> logger, IOptions<SmscOptions> options)
    {
        _logger = logger;
        _options = options.Value;
        _connectionState = SmppConnectionState.Closed;
    }

    public Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ConnectCore(null);
    }

    private Task ConnectCore(long? retryGeneration)
    {
        long generation;
        lock (_syncRoot)
        {
            if (retryGeneration.HasValue && retryGeneration != _generation)
                return Task.CompletedTask;
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_connectionState != SmppConnectionState.Closed)
            {
                _logger.LogWarning("ConnectAsync called while not in a closed state. Current state: {ConnectionState}", _connectionState);
                return Task.CompletedTask;
            }

            generation = ++_generation;
            StopReconnectTimer();
            QueueState(SmppConnectionState.Connecting);
        }
        PublishChanges();
        lock (_syncRoot)
            if (generation != _generation) return Task.CompletedTask;

        SmppClientSession session;
        try
        {
            var bindInfo = new SessionBindInfo
            {
                ServerName = _options.Host,
                Port = _options.Port,
                SystemID = _options.SystemId,
                Password = _options.Password
            };
            var encodingService = new SmppEncodingService();

            _logger.LogInformation("Binding SMPP session...");
            session = CreateAndBindSession(bindInfo, encodingService);
            lock (_syncRoot)
            {
                if (_generation == generation)
                {
                    session.SessionClosed += OnSessionClosed;
                    session.PduReceived += OnPduReceived;
                    if (session.State == SmppSessionState.Closed)
                    {
                        session.SessionClosed -= OnSessionClosed;
                        session.PduReceived -= OnPduReceived;
                        throw new InvalidOperationException("The SMPP session ended during binding.");
                    }
                    _session = session;
                    QueueState(SmppConnectionState.Bound);
                    return Task.CompletedTask;
                }
            }
        }
        catch (Exception ex)
        {
            lock (_syncRoot)
            {
                if (_generation != generation) return Task.CompletedTask;
                _logger.LogError("SMPP binding failed ({ErrorType}).", ex.GetType().Name);
                QueueState(SmppConnectionState.Closed);
                StartReconnectTimer(generation);
            }
            throw;
        }
        finally { PublishChanges(); }

        // A disconnect or disposal won while the synchronous bind was in flight.
        // A transport cleanup failure must reach the caller, not be mistaken for a failed bind.
        session.EndSession();
        return Task.CompletedTask;
    }

    public Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        SmppClientSession? session;
        lock (_syncRoot)
        {
            StopReconnectTimer();
            if (_connectionState == SmppConnectionState.Unbinding)
                return Task.CompletedTask;
            ++_generation;
            if (_connectionState == SmppConnectionState.Closed)
                return Task.CompletedTask;

            session = _session;
            _session = null;
            if (session is not null)
            {
                session.SessionClosed -= OnSessionClosed;
                session.PduReceived -= OnPduReceived;
            }
            QueueState(SmppConnectionState.Unbinding);
        }

        try { PublishChanges(); }
        finally
        {
            try { session?.EndSession(); }
            finally
            {
                lock (_syncRoot) QueueState(SmppConnectionState.Closed);
                PublishChanges();
            }
        }
        return Task.CompletedTask;
    }

    public async Task<SubmitSmResp> SendSingleSmsAsync(SubmitSm pdu, CancellationToken cancellationToken = default)
    {
        SmppClientSession session;
        lock (_syncRoot)
        {
            if (_connectionState != SmppConnectionState.Bound || _session is null)
                throw new InvalidOperationException($"Cannot send SMS while connection state is {_connectionState}. Client must be bound.");
            session = _session;
        }

        _logger.LogDebug("Sending SubmitSm sequence {SequenceNumber}", pdu.Header.SequenceNumber);
        var response = await session.SendPduAsync(pdu, 30000, cancellationToken).ConfigureAwait(false);
        return response as SubmitSmResp ?? throw new InvalidOperationException("Unexpected response to submit_sm.");
    }

    protected virtual SmppClientSession CreateAndBindSession(SessionBindInfo bindInfo, SmppEncodingService encodingService)
    {
        return SmppClientSession.Bind(bindInfo, 30000, encodingService);
    }

    private void OnSessionClosed(object? sender, SmppSessionClosedEventArgs e)
    {
        lock (_syncRoot)
        {
            if (_session is null || !ReferenceEquals(sender, _session)) return;
            var generation = _generation;
            _session.SessionClosed -= OnSessionClosed;
            _session.PduReceived -= OnPduReceived;
            _session = null;
            _logger.LogInformation("SMPP session closed. Reason: {Reason}", e.Reason);
            QueueState(SmppConnectionState.Closed);
            if (e.Reason == SmppSessionCloseReason.TcpIpSessionError)
                StartReconnectTimer(generation);
        }
        PublishChanges();
    }

    private void OnPduReceived(object? sender, PduReceivedEventArgs e)
    {
        if (e.Request is DeliverSm deliverSm)
        {
            var eventArgs = new DeliverSmEventArgs(deliverSm);
            DeliverSmReceived?.Invoke(this, eventArgs);
        }
    }

    // Called under _syncRoot. Publish in order even when an observer itself disconnects.
    private void QueueState(SmppConnectionState next)
    {
        if (_connectionState == next) return;
        _stateChanges.Enqueue(new SmppConnectionStateChangedEventArgs(next, _connectionState));
        _connectionState = next;
    }

    private void PublishChanges()
    {
        lock (_syncRoot)
        {
            if (_notifying) return;
            _notifying = true;
        }
        while (true)
        {
            SmppConnectionStateChangedEventArgs args;
            lock (_syncRoot)
            {
                if (_stateChanges.Count == 0)
                {
                    _notifying = false;
                    return;
                }
                args = _stateChanges.Dequeue();
            }

            if (ConnectionStateChanged is not { } observers) continue;
            foreach (EventHandler<SmppConnectionStateChangedEventArgs> observer in observers.GetInvocationList())
            {
                try { observer(this, args); }
                catch (Exception ex)
                {
                    _logger.LogWarning("SMPP state observer failed during {State} ({ErrorType}).",
                        args.NewState, ex.GetType().Name);
                }
            }
        }
    }

    // Called under _syncRoot. A queued callback must not reconnect after an explicit disconnect.
    private void StartReconnectTimer(long generation)
    {
        if (!_options.Reconnect || _options.ReconnectInterval <= 0 || _disposed || generation != _generation) return;
        StopReconnectTimer();
        _reconnectTimer = new Timer(_ =>
        {
            try { ConnectCore(generation).GetAwaiter().GetResult(); }
            catch (Exception ex) { _logger.LogError("Reconnect attempt failed ({ErrorType}).", ex.GetType().Name); }
        }, null, _options.ReconnectInterval, Timeout.Infinite);
    }

    private void StopReconnectTimer()
    {
        _reconnectTimer?.Dispose();
        _reconnectTimer = null;
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (disposing)
        {
            lock (_syncRoot)
                _disposed = true;
            DisconnectAsync().GetAwaiter().GetResult();
        }
    }
}
