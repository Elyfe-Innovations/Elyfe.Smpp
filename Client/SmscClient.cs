using JamaaTech.Smpp.Net.Lib;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Net.Sockets;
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
            ChangeState(SmppConnectionState.Connecting);
        }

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
            var session = CreateAndBindSession(bindInfo, encodingService);
            lock (_syncRoot)
            {
                if (_generation == generation)
                {
                    session.SessionClosed += OnSessionClosed;
                    session.PduReceived += OnPduReceived;
                    if (session.State == SmppSessionState.Closed)
                        throw new InvalidOperationException("The SMPP session ended during binding.");
                    _session = session;
                    ChangeState(SmppConnectionState.Bound);
                    return Task.CompletedTask;
                }
            }

            // A disconnect or disposal won while the synchronous bind was in flight.
            session.EndSession();
        }
        catch (Exception ex)
        {
            lock (_syncRoot)
            {
                if (_generation != generation) return Task.CompletedTask;
                _logger.LogError("SMPP binding failed ({ErrorType}).", ex.GetType().Name);
                _session = null;
                ChangeState(SmppConnectionState.Closed);
                StartReconnectTimer(generation);
            }
            throw;
        }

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
            ChangeState(SmppConnectionState.Unbinding);
        }

        try { session?.EndSession(); }
        finally { ChangeState(SmppConnectionState.Closed); }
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
            ChangeState(SmppConnectionState.Closed);
            if (e.Reason == SmppSessionCloseReason.TcpIpSessionError)
                StartReconnectTimer(generation);
        }
    }

    private void OnPduReceived(object? sender, PduReceivedEventArgs e)
    {
        if (e.Request is DeliverSm deliverSm)
        {
            var eventArgs = new DeliverSmEventArgs(deliverSm);
            DeliverSmReceived?.Invoke(this, eventArgs);
        }
    }

    private void ChangeState(SmppConnectionState newState)
    {
        SmppConnectionState oldState;
        lock (_syncRoot)
        {
            if (_connectionState == newState) return;
            oldState = _connectionState;
            _connectionState = newState;
        }
        ConnectionStateChanged?.Invoke(this, new SmppConnectionStateChangedEventArgs(newState, oldState));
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
