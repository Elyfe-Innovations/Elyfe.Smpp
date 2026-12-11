/************************************************************************
 * Copyright (C) 2008 Jamaa Technologies
 *
 * This file is part of Jamaa SMPP Client Library.
 *
 * Jamaa SMPP Client Library is free software. You can redistribute it and/or modify
 * it under the terms of the Microsoft Reciprocal License (Ms-RL)
 *
 * You should have received a copy of the Microsoft Reciprocal License
 * along with Jamaa SMPP Client Library; See License.txt for more details.
 *
 * Author: Benedict J. Tesha
 * benedict.tesha@jamaatech.com, www.jamaatech.com
 *
 ************************************************************************/

using System;
using System.Threading;
using System.Threading.Tasks;
using System.Diagnostics;
using JamaaTech.Smpp.Net.Lib;
using JamaaTech.Smpp.Net.Lib.Protocol;
using JamaaTech.Smpp.Net.Lib.Util;
using JamaaTech.Smpp.Net.Lib.Protocol.Tlv;
using JamaaTech.Smpp.Net.Lib.Logging;
using Microsoft.Extensions.Logging;

namespace JamaaTech.Smpp.Net.Client
{
    public class SmppClient : IDisposable
    {
        private readonly ILogger _logger;

        #region Variables
        private SmppConnectionProperties vProperties;
        private SmppClientSession vTrans;
        private SmppClientSession vRecv;
        private Exception vLastException;
        private SmppConnectionState vState;
        private SemaphoreSlim vConnSemaphore;
        private Thread vConnThread;
        private System.Threading.Timer vTimer;
        private int vTimeOut;
        private int vAutoReconnectDelay;
        private string vName;
        private int vKeepAliveInterval;
        private int vMessageAcknowledgementTimeout;
        private SendMessageCallBack vSendMessageCallBack;
        private volatile bool vStarted;
        // Bumped by Shutdown. A connect that began before a shutdown closes the session it opens,
        // so a client that was shut down mid-connect never leaves a bound session behind.
        private int vShutdownGeneration;
        private SmppEncodingService vSmppEncodingService;
        //--
        private static TraceSwitch vTraceSwitch = new TraceSwitch("SmppClientSwitch", "SmppClient trace switch");
        #endregion

        #region Events

        /// <summary>
        /// Occurs when a message is received
        /// </summary>
        public event EventHandler<MessageEventArgs> MessageReceived;

        /// <summary>
        /// Occurs when a message delivery notification is received. Handlers can call
        /// <see cref="MessageEventArgs.DeferAcknowledgement"/> before returning to defer the response.
        /// </summary>
        public event EventHandler<MessageEventArgs> MessageDelivered;

        /// <summary>
        /// Occurs when connection state changes
        /// </summary>
        public event EventHandler<ConnectionStateChangedEventArgs> ConnectionStateChanged;

        /// <summary>
        /// Occurs when a message is successfully sent
        /// </summary>
        public event EventHandler<MessageEventArgs> MessageSent;

        /// <summary>
        /// Occurs when a message pdu (part) is successfully sent
        /// </summary>
        public event EventHandler<MessagePduEventArgs> MessagePduSent;

        /// <summary>
        /// Occurs when <see cref="SmppClient"/> is started or shut down
        /// </summary>
        public event EventHandler<StateChangedEventArgs> StateChanged;
        #endregion

        #region Constructors
        /// <summary>
        /// Creates a new <see cref="SmppClient"/> that logs through the ambient
        /// <see cref="SmppLog"/> factory.
        /// </summary>
        public SmppClient()
            : this(null)
        {
        }

        /// <summary>
        /// Creates a new <see cref="SmppClient"/> that logs through <paramref name="loggerFactory"/>.
        /// </summary>
        /// <param name="loggerFactory">
        /// The factory to log through, or <see langword="null"/> to use the ambient <see cref="SmppLog"/> factory.
        /// </param>
        public SmppClient(ILoggerFactory loggerFactory)
        {
            _logger = loggerFactory == null
                ? SmppLog.For<SmppClient>()
                : loggerFactory.CreateLogger<SmppClient>();
            vProperties = new SmppConnectionProperties();
            vSmppEncodingService = new SmppEncodingService();
            vConnSemaphore = new SemaphoreSlim(1, 1);
            vAutoReconnectDelay = 10000;
            vTimeOut = 5000;
            //--
            vTimer = new System.Threading.Timer(AutoReconnectTimerEventHandler, null, Timeout.Infinite, vAutoReconnectDelay);
            //--
            vName = "";
            vState = SmppConnectionState.Closed;
            vKeepAliveInterval = 30000;
            vMessageAcknowledgementTimeout = 10000;
            //--
            vSendMessageCallBack += SendMessage;
        }

        #endregion

        #region Properties
        /// <summary>
        /// Gets or sets a value indicating the time in miliseconds to wait before attemping to reconnect after a connection is lost
        /// </summary>
        public int AutoReconnectDelay
        {
            get { return vAutoReconnectDelay; }
            set { vAutoReconnectDelay = value; }
        }

        /// <summary>
        /// Gets or sets the time in milliseconds a received message or receipt waits for work deferred with
        /// <see cref="MessageEventArgs.DeferAcknowledgement"/> before it is rejected for redelivery.
        /// Keep it below the SMSC's response timer. Defaults to 10000.
        /// </summary>
        public int MessageAcknowledgementTimeout
        {
            get { return vMessageAcknowledgementTimeout; }
            set
            {
                if (value <= 0) { throw new ArgumentOutOfRangeException(nameof(value), "The acknowledgement timeout must be positive."); }
                vMessageAcknowledgementTimeout = value;
            }
        }

        /// <summary>
        /// Indicates the current state of <see cref="SmppClient"/>
        /// </summary>
        public SmppConnectionState ConnectionState
        {
            get { return vState; }
        }

        /// <summary>
        /// Gets or sets a value that indicates the time in miliseconds in which Enquire Link PDUs are periodically sent
        /// </summary>
        public int KeepAliveInterval
        {
            get { return vKeepAliveInterval; }
            set { vKeepAliveInterval = value; }
        }

        /// <summary>
        /// Gets or sets a value that specifies the name for this <see cref="SmppClient"/>
        /// </summary>
        public string Name
        {
            get { return vName; }
            set { vName = value; }
        }

        /// <summary>
        /// Gets an instance of <see cref="SmppConnectionProperties"/> that represents connection properties for this <see cref="SmppClient"/>
        /// </summary>
        public SmppConnectionProperties Properties
        {
            get { return vProperties; }
        }

        /// <summary>
        /// Gets or sets a value that speficies the amount of time after which a synchronous <see cref="SmppClient.SendMessage"/> call will timeout
        /// </summary>
        public int ConnectionTimeout
        {
            get { return vTimeOut; }
            set { vTimeOut = value; }
        }

        /// <summary>
        /// Gets a <see cref="System.Boolean"/> value indicating if an instance of <see cref="SmppClient"/> is started
        /// </summary>
        public bool Started
        {
            get { return vStarted; }
        }

        public SmppEncodingService SmppEncodingService
        {
            get { return vSmppEncodingService; }
            set { vSmppEncodingService = value; }
        }

        /// <summary>
        /// Gets a <see cref="System.Exception"/> indicating if an instance of <see cref="SmppClient"/> has an occurred exception while connecting.
        /// </summary>
        /// <value>
        /// The last exception.
        /// </value>
        public Exception LastException
        {
            get { return vLastException; }
        }
        #endregion

        #region Methods
        #region Interface Methods
        /// <summary>
        /// Sends message to a remote SMPP server
        /// </summary>
        /// <param name="message">A message to send</param>
        /// <param name="timeOut">A value in miliseconds after which the send operation times out</param>
        public virtual void SendMessage(ShortMessage message, int timeOut)
        {
            if (message == null) { throw new ArgumentNullException(nameof(message)); }

            //Check if connection is open
            if (vState != SmppConnectionState.Connected)
            { throw new SmppClientException("Sending message operation failed because the SmppClient is not connected"); }

            string messageId = message.ReceiptedMessageId;
            var srcAddress = new SmppAddress(vProperties.AddressTon, vProperties.AddressNpi, string.IsNullOrWhiteSpace(message.SourceAddress) ? Properties.SourceAddress : message.SourceAddress);
            var destAddress = new SmppAddress() { Address = message.DestinationAddress };

            foreach (SendSmPDU pdu in message.GetMessagePDUs(vProperties.DefaultEncoding, vSmppEncodingService, destAddress, srcAddress))
            {
                if (_logger.IsEnabled(LogLevel.Debug))
                    _logger.LogDebug("SendMessage SendSmPDU: {Pdu}", LoggingExtensions.DumpString(pdu, vSmppEncodingService));
                ResponsePDU resp = SendPdu(pdu, timeOut);
                var submitSmResp = resp as SubmitSmResp;
                if (submitSmResp != null)
                {
                    if (_logger.IsEnabled(LogLevel.Debug))
                        _logger.LogDebug("SendMessage Response: {Response}", LoggingExtensions.DumpString(resp, vSmppEncodingService));
                    messageId = ((SubmitSmResp)resp).MessageID;
                }
                // Set the message id only if we have a valid message id
                // when Response is default, id is null or empty
                if (!string.IsNullOrWhiteSpace(messageId)) message.ReceiptedMessageId = messageId;
                RaiseMessagePduSentEvent(message, pdu);
            }
            RaiseMessageSentEvent(message);
        }

        /// <summary>
        /// Send PDU to a remote SMPP server 
        /// </summary>
        /// <param name="pdu"><see cref="RequestPDU"/></param>
        /// <param name="timeout">A value in miliseconds after which the send operation times out</param>
        /// <returns><see cref="ResponsePDU"/></returns>
        public virtual ResponsePDU SendPdu(RequestPDU pdu, int timeout)
        {
            var resp = vTrans.SendPdu(pdu, timeout);
            if (resp.Header.ErrorCode != SmppErrorCode.ESME_ROK)
            { throw new SmppException(resp.Header.ErrorCode); }

            return resp;
        }

        /// <summary>
        /// Send PDU to a remote SMPP server asynchronously
        /// </summary>
        /// <param name="pdu"><see cref="RequestPDU"/></param>
        /// <param name="timeout">A value in miliseconds after which the send operation times out</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns><see cref="ResponsePDU"/></returns>
        public virtual async Task<ResponsePDU> SendPduAsync(RequestPDU pdu, int timeout, CancellationToken cancellationToken = default)
        {
            var resp = await vTrans.SendPduAsync(pdu, timeout, cancellationToken).ConfigureAwait(false);
            if (resp.Header.ErrorCode != SmppErrorCode.ESME_ROK)
            { throw new SmppException(resp.Header.ErrorCode); }

            return resp;
        }

        /// <summary>
        /// Sends message to a remote SMPP server
        /// </summary>
        /// <param name="message">A message to send</param>
        public virtual void SendMessage(ShortMessage message)
        {
            SendMessage(message, vTrans.DefaultResponseTimeout);
        }

        /// <summary>
        /// Sends message asynchronously to a remote SMPP server
        /// </summary>
        /// <param name="message">A message to send</param>
        /// <param name="timeout">A value in miliseconds after which the send operation times out</param>
        /// <returns>A task representing the asynchronous send message operation</returns>
        public virtual async Task SendMessageAsync(ShortMessage message, int timeout, CancellationToken cancellationToken = default)
        {
            if (message == null) { throw new ArgumentNullException(nameof(message)); }

            //Check if connection is open
            if (vState != SmppConnectionState.Connected)
            { throw new SmppClientException("Sending message operation failed because the SmppClient is not connected"); }

            string messageId = message.ReceiptedMessageId;
            var srcAddress = new SmppAddress(vProperties.AddressTon, vProperties.AddressNpi, string.IsNullOrWhiteSpace(message.SourceAddress) ? Properties.SourceAddress : message.SourceAddress);
            var destAddress = new SmppAddress(){ Address = message.DestinationAddress};
            
            foreach (SendSmPDU pdu in message.GetMessagePDUs(vProperties.DefaultEncoding, vSmppEncodingService,destAddress, srcAddress))
            {
                if (_logger.IsEnabled(LogLevel.Debug))
                    _logger.LogDebug("SendMessage SendSmPDU: {Pdu}", LoggingExtensions.DumpString(pdu, vSmppEncodingService));
                ResponsePDU resp = await SendPduAsync(pdu, timeout, cancellationToken).ConfigureAwait(false);
                var submitSmResp = resp as SubmitSmResp;
                if (submitSmResp != null)
                {
                    if (_logger.IsEnabled(LogLevel.Debug))
                        _logger.LogDebug("SendMessage Response: {Response}", LoggingExtensions.DumpString(resp, vSmppEncodingService));
                    messageId = ((SubmitSmResp)resp).MessageID;
                }
                message.ReceiptedMessageId = messageId;
                RaiseMessagePduSentEvent(message, pdu);
            }

            RaiseMessageSentEvent(message);

        }

        /// <summary>
        /// Sends message asynchronously to a remote SMPP server
        /// </summary>
        /// <param name="message">A message to send</param>
        /// <returns>A task representing the asynchronous send message operation</returns>
        public virtual async Task SendMessageAsync(ShortMessage message)
        {
            int timeout = vTrans.DefaultResponseTimeout;
            await SendMessageAsync(message, timeout);
        }


        /// <summary>
        /// Starts <see cref="SmppClient"/> and immediately connects to a remote SMPP server
        /// </summary>
        public virtual void Start()
        {

            vStarted = true;
            vTimer.Change(0, vAutoReconnectDelay);
            RaiseStateChangedEvent(true);
        }

        /// <summary>
        /// Starts <see cref="SmppClient"/> and waits for a specified amount of time before establishing connection
        /// </summary>
        /// <param name="connectDelay">A value in miliseconds to wait before establishing connection</param>
        public virtual void Start(int connectDelay)
        {
            if (connectDelay < 0) { connectDelay = 0; }
            vStarted = true;
            vTimer.Change(connectDelay, vAutoReconnectDelay);
            RaiseStateChangedEvent(true);
        }

        /// <summary>
        /// Immediately attempts to reestablish a lost connection without waiting for <see cref="SmppClient"/> to automatically reconnect
        /// </summary>
        public virtual void ForceConnect()
        {
            Open(vTimeOut, Volatile.Read(ref vShutdownGeneration));
        }

        /// <summary>
        /// Immediately attempts to reestablish a lost connection without waiting for <see cref="SmppClient"/> to automatically reconnect
        /// </summary>
        /// <param name="timeout">A time in miliseconds after which a connection operation times out</param>
        public virtual void ForceConnect(int timeout)
        {
            Open(timeout, Volatile.Read(ref vShutdownGeneration));
        }

        /// <summary>
        /// Shuts down <see cref="SmppClient"/>
        /// </summary>
        public virtual void Shutdown()
        {
            if (!vStarted) { return; }
            vStarted = false;
            // After clearing vStarted: a reconnect timer that still saw the client started read the
            // generation before this increment, so its connect closes whatever it opens.
            Interlocked.Increment(ref vShutdownGeneration);
            StopTimer();
            CloseSession();
            RaiseStateChangedEvent(false);
        }

        /// <summary>
        /// Restarts <see cref="SmppClient"/>
        /// </summary>
        public virtual void Restart()
        {
            Shutdown();
            Start();
        }
        #endregion

        #region Helper Methods
        private void Open(int timeOut, int shutdownGeneration)
        {
            // Wait(0) takes the slot only if no other thread is connecting; the loser
            // then waits for the winner and reports the winner's outcome. A SemaphoreSlim
            // rather than a Monitor: unlike a lock it is not reentrant, so a nested Open
            // on the connecting thread waits instead of slipping through, and there is no
            // release path that can run without a matching acquire.
            if (vConnSemaphore.Wait(0))
            {
                vConnThread = Thread.CurrentThread;
                try
                {
                    //No thread is in a connecting or reconnecting state
                    if (vState != SmppConnectionState.Closed)
                    {
                        vLastException = new InvalidOperationException("You cannot open while the instance is already connected");
                        throw vLastException;
                    }
                    //
                    SessionBindInfo bindInfo = null;
                    bool useSepConn = false;
                    lock (vProperties.SyncRoot)
                    {
                        bindInfo = vProperties.GetBindInfo();
                        useSepConn = vProperties.CanSeparateConnections;
                    }
                    try { OpenSession(bindInfo, useSepConn, timeOut); }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "OpenSession failed");
                        if (vTraceSwitch.TraceError) { Trace.TraceError(ex.ToString()); }
                        vLastException = ex; throw;
                    }
                    vLastException = null;
                    if (shutdownGeneration != Volatile.Read(ref vShutdownGeneration))
                    {
                        // Shut down while binding. Nothing is listening to this client any more, so a session
                        // left open would accept the SMSC's messages and receipts and lose them.
                        _logger.LogWarning("200026:SMPP bind completed after the client was shut down; closing the session");
                        CloseSession();
                    }
                }
                finally
                {
                    vConnThread = null;
                    vConnSemaphore.Release();
                }
            }
            else
            {
                // Re-entered synchronously from the connecting thread (e.g. ForceConnect
                // from a ConnectionStateChanged handler raised inside OpenSession). The
                // semaphore is not reentrant, so waiting here would deadlock; report the
                // already-open error the inner state check would raise instead.
                if (ReferenceEquals(vConnThread, Thread.CurrentThread))
                {
                    throw new InvalidOperationException("You cannot open while the instance is already connected");
                }

                //Another thread is already in either a connecting or reconnecting state
                //Wait until the thread finishes
                vConnSemaphore.Wait();
                try
                {
                    //Now, the thread has finished connecting,
                    //Check on the result if the thread encountered any problem during connection
                    if (vLastException != null) { throw vLastException; }
                }
                finally
                {
                    vConnSemaphore.Release();
                }
            }
        }

        private void OpenSession(SessionBindInfo bindInfo, bool useSeparateConnections, int timeOut)
        {
            ChangeState(SmppConnectionState.Connecting);
            if (useSeparateConnections)
            {
                //Create two separate sessions for sending and receiving
                SmppClientSession recv = null;
                SmppClientSession trans = null;
                try
                {
                    bindInfo.AllowReceive = true;
                    bindInfo.AllowTransmit = false;
                    recv = SmppClientSession.Bind(bindInfo, timeOut, vSmppEncodingService);
                    vRecv = recv;
                    InitializeSession(recv);
                    //--
                    bindInfo.AllowReceive = false;
                    bindInfo.AllowTransmit = true;
                    trans = SmppClientSession.Bind(bindInfo, timeOut, vSmppEncodingService);
                    vTrans = trans;
                    InitializeSession(trans);
                }
                catch
                {
                    AbandonOpen(recv, trans);
                    throw;
                }
                ChangeState(SmppConnectionState.Connected);
            }
            else
            {
                //Use a single session for both sending and receiving
                bindInfo.AllowTransmit = true;
                bindInfo.AllowReceive = true;
                SmppClientSession session = null;
                try
                {
                    session = SmppClientSession.Bind(bindInfo, timeOut, vSmppEncodingService);
                    vTrans = session;
                    vRecv = session;
                    InitializeSession(session);
                    ChangeState(SmppConnectionState.Connected);
                }
                catch (SmppException ex)
                {
                    if (ex.ErrorCode == SmppErrorCode.ESME_RINVCMDID)
                    {
                        //If SMSC returns ESME_RINVCMDID (Invalid command id)
                        //the SMSC might not be supporting the BindTransceiver PDU
                        //Therefore, we can try to use bind with separate connections
                        OpenSession(bindInfo, true, timeOut);
                    }
                    else
                    {
                        AbandonOpen(session, null);
                        throw;
                    }
                }
                catch
                {
                    AbandonOpen(session, null);
                    throw;
                }
            }
        }

        private void CloseSession()
        {
            SmppConnectionState oldState = vState;
            if (oldState != SmppConnectionState.Closed)
            {
                vState = SmppConnectionState.Closed;
                RaiseConnectionStateChangeEvent(SmppConnectionState.Closed, oldState);
            }
            // Drain the sessions even when already Closed: a session left behind in that state would
            // otherwise survive Shutdown, still bound and accepting the SMSC's messages and receipts.
            // Take the sessions first: Shutdown and a connecting thread can close at the same time.
            var trans = Interlocked.Exchange(ref vTrans, null);
            var recv = Interlocked.Exchange(ref vRecv, null);
            if (trans != null) { trans.EndSession(); }
            if (recv != null && !ReferenceEquals(recv, trans)) { recv.EndSession(); }
        }

        /// <summary>
        /// Unwinds a failed <see cref="OpenSession"/>. A session that bound before the failure must not
        /// stay open unowned, or it would accept the SMSC's messages and receipts with nobody to hand
        /// them to. The sessions leave the fields before the state changes, so the
        /// <see cref="SmppClientSession.SessionClosed"/> handler that ending them queues finds nothing
        /// left to close and does not report a second state change. A <see cref="ConnectionStateChanged"/>
        /// handler that throws on Closed is logged rather than allowed to skip ending the sessions or to
        /// replace the bind failure the caller rethrows.
        /// </summary>
        private void AbandonOpen(SmppClientSession first, SmppClientSession second)
        {
            Interlocked.CompareExchange(ref vRecv, null, first);
            Interlocked.CompareExchange(ref vTrans, null, first);
            if (second != null)
            {
                Interlocked.CompareExchange(ref vRecv, null, second);
                Interlocked.CompareExchange(ref vTrans, null, second);
            }
            try { ChangeState(SmppConnectionState.Closed); }
            catch (Exception ex)
            {
                _logger.LogError(ex, "200027:SMPP ConnectionStateChanged handler failed while abandoning a failed bind");
            }
            finally
            {
                EndSessionQuietly(first);
                if (!ReferenceEquals(second, first)) { EndSessionQuietly(second); }
                //Start reconnect timer
                StartTimer();
            }
        }

        private static void EndSessionQuietly(SmppClientSession session)
        {
            if (session == null) { return; }
            try { session.EndSession(); }
            catch { /*Already closed*/ }
        }

        private void InitializeSession(SmppClientSession session)
        {
            session.EnquireLinkInterval = vKeepAliveInterval;
            session.PduReceived += PduReceivedEventHander;
            session.SessionClosed += SessionClosedEventHandler;
        }

        private void ChangeState(SmppConnectionState newState)
        {
            SmppConnectionState oldState = SmppConnectionState.Closed;
            oldState = vState;
            vState = newState;
            vProperties.SmscId = newState == SmppConnectionState.Connected ? vTrans?.SmscID ?? "" : "";
            RaiseConnectionStateChangeEvent(newState, oldState);
        }

        private void RaiseMessageSentEvent(ShortMessage message)
        {
            MessageSent?.Invoke(this, new MessageEventArgs(message));
        }

        private void RaiseMessagePduSentEvent(ShortMessage message, SendSmPDU pdu)
        {
            MessagePduSent?.Invoke(this, new MessagePduEventArgs(message, pdu));
        }

        private void RaiseConnectionStateChangeEvent(SmppConnectionState newState, SmppConnectionState oldState)
        {
            var handlers = ConnectionStateChanged;
            if (handlers == null) { return; }
            ConnectionStateChangedEventArgs e = new ConnectionStateChangedEventArgs(newState, oldState, vAutoReconnectDelay);
            handlers(this, e);
            if (e.ReconnectInteval < 5000) { e.ReconnectInteval = 5000; }
            Interlocked.Exchange(ref vAutoReconnectDelay, e.ReconnectInteval);
        }

        private void RaiseStateChangedEvent(bool started)
        {
            var handlers = StateChanged;
            if (handlers == null) { return; }
            StateChangedEventArgs e = new StateChangedEventArgs(started);
            handlers(this, e);
        }

        private void PduReceivedEventHander(object sender, PduReceivedEventArgs e)
        {
            //This handler is interested in SingleDestinationPDU only
            SingleDestinationPDU pdu = e.Request as SingleDestinationPDU;
            if (pdu == null) { return; }

            if (_logger.IsEnabled(LogLevel.Debug))
                _logger.LogDebug("Received PDU: {Pdu}", LoggingExtensions.DumpString(pdu, vSmppEncodingService));

            if (vTraceSwitch.TraceVerbose)
            {
                Trace.WriteLine(string.Format("PduReceived: RequestType: {0}", e.Request?.GetType()?.Name));
            }
            ShortMessage message = null;
            try { message = MessageFactory.CreateMessage(pdu); }
            catch (SmppException smppEx)
            {
                // The PDU holds the subscriber's number and text: log its shape, dump it only at Debug.
                _logger.LogError(smppEx, "200019:SMPP message decoding failure - {ErrorCode} - {CommandType} esm_class 0x{EsmClass:X2} data_coding {DataCoding} ({CommandLength} bytes)",
                    smppEx.ErrorCode, pdu.Header.CommandType, (byte)pdu.EsmClass, pdu.DataCoding, pdu.Header.CommandLength);
                if (_logger.IsEnabled(LogLevel.Debug))
                    _logger.LogDebug("200019:Undecodable PDU: {Pdu}", new ByteBuffer(pdu.GetBytes()).DumpString());
                if (vTraceSwitch.TraceError)
                {
                    Trace.WriteLine(string.Format(
                        "200019:SMPP message decoding failure - {0} - {1} {2};",
                        smppEx.ErrorCode, new ByteBuffer(pdu.GetBytes()).DumpString(), smppEx.Message));
                }
                //Notify the SMSC that we encountered an error while processing the message
                e.Response = pdu.CreateDefaultResponse();
                e.Response.Header.ErrorCode = smppEx.ErrorCode;
                return;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "200019:SMPP message decoding failure - {CommandType} esm_class 0x{EsmClass:X2} data_coding {DataCoding} ({CommandLength} bytes)",
                    pdu.Header.CommandType, (byte)pdu.EsmClass, pdu.DataCoding, pdu.Header.CommandLength);
                if (_logger.IsEnabled(LogLevel.Debug))
                    _logger.LogDebug("200019:Undecodable PDU: {Pdu}", new ByteBuffer(pdu.GetBytes()).DumpString());
                if (vTraceSwitch.TraceError)
                {
                    Trace.WriteLine(string.Format(
                        "200019:SMPP message decoding failure - {0} {1};",
                        new ByteBuffer(pdu.GetBytes()).DumpString(), ex.Message));
                }
                //Let the receiver know that this message was rejected
                e.Response = pdu.CreateDefaultResponse();
                e.Response.Header.ErrorCode = SmppErrorCode.ESME_RX_P_APPN; //ESME Receiver Reject Message
                return;
            }

            if (message != null && _logger.IsEnabled(LogLevel.Debug))
                _logger.LogDebug("PduReceived: message: {Message}", LoggingExtensions.DumpString(message, vSmppEncodingService));

            if (vTraceSwitch.TraceVerbose)
            {
#if DEBUG
                Console.WriteLine(string.Format("PduReceived: pdu: Header:{0}, EsmClass:{1}, ServiceType:{2}, DataCoding:{3}", pdu.Header, pdu.EsmClass, pdu.ServiceType, pdu.DataCoding));
#endif
                Trace.WriteLine(string.Format("PduReceived: pdu: Header:{0}, EsmClass:{1}, ServiceType:{2}, DataCoding:{3}", pdu.Header, pdu.EsmClass, pdu.ServiceType, pdu.DataCoding));
                if (message != null)
                    Trace.WriteLine(string.Format("PduReceived: message: DestinationAddress:{0}, MessageCount:{1}, ReceiptedMessageId:{2}, RegisterDeliveryNotification:{3}, SegmentID:{4}, SequenceNumber:{5}, SourceAddress:{6}, UserMessageReference:{7}",
                                                    message.DestinationAddress, message.MessageCount, message.ReceiptedMessageId, message.RegisterDeliveryNotification, message.SegmentID, message.SequenceNumber, message.SourceAddress, message.UserMessageReference));
            }
            switch (ClassifyDelivery(pdu.EsmClass))
            {
                case DeliveryKind.MobileOriginated:
                    // Read the event once: the connector detaches its handlers when it replaces a client.
                    var receivedHandlers = MessageReceived;
                    if (receivedHandlers == null)
                    {
                        // Nobody can process it. A temporary error lets the SMSC redeliver it, where an
                        // acknowledgement would lose it.
                        _logger.LogWarning(
                            "200025:SMPP {CommandType} carries a mobile-originated message but no MessageReceived handler is attached; rejected with ESME_RX_T_APPN so the SMSC can redeliver it",
                            pdu.Header.CommandType);
                        e.Response = pdu.CreateDefaultResponse();
                        e.Response.Header.ErrorCode = SmppErrorCode.ESME_RX_T_APPN;
                        return;
                    }
                    DispatchIncomingMessage(e, pdu, message, receivedHandlers);
                    return;
                case DeliveryKind.Unclassified:
                    // Acknowledged (the default response) but neither a message nor a receipt, so nothing
                    // downstream sees it. Say so: a silent drop here once looked like "the SMSC sends nothing".
                    _logger.LogWarning(
                        "200024:SMPP {CommandType} with esm_class 0x{EsmClass:X2} is neither a mobile-originated message nor a delivery receipt; it was acknowledged and not processed",
                        pdu.Header.CommandType, (byte)pdu.EsmClass);
                    return;
            }
            //A delivery receipt
            {
                // Extract receipted message id
                message.ReceiptedMessageId = pdu.GetOptionalParamString(Tag.receipted_message_id);
                // Extract receipted message state
                message.MessageState = pdu.GetOptionalParamByte<MessageState>(Tag.message_state);
                // Extract receipted network error code
                message.NetworkErrorCode = pdu.GetOptionalParamBytes(Tag.network_error_code);
                // Extract user message reference
                message.UserMessageReference = pdu.GetOptionalParamString(Tag.user_message_reference);
                // A client may subscribe only to mobile-originated messages.
                // Preserve immediate success for receipts without a subscriber.
                var deliveredHandlers = MessageDelivered;
                if (deliveredHandlers != null)
                    DispatchIncomingMessage(e, pdu, message, deliveredHandlers);
            }
        }

        private void DispatchIncomingMessage(PduReceivedEventArgs e, SingleDestinationPDU pdu,
            ShortMessage message, EventHandler<MessageEventArgs> handlers)
        {
            var received = new MessageEventArgs(message);
            try { handlers(this, received); }
            catch (Exception ex)
            {
                ObserveLateFailure(received.CloseDeferredAcknowledgement(), pdu.Header.CommandType);
                LogRejectedMessage(pdu.Header.CommandType, ex);
                e.Response = RejectForRedelivery(pdu);
                return;
            }

            var deferred = received.CloseDeferredAcknowledgement();
            if (deferred != null) { e.DeferredResponse = AcknowledgeWhenProcessedAsync(pdu, deferred); }
        }

        /// <summary>
        /// The response to a message whose acknowledgement a <see cref="MessageReceived"/> handler deferred:
        /// <c>ESME_ROK</c> once the work succeeds, otherwise <c>ESME_RX_T_APPN</c> so the SMSC redelivers it.
        /// Nothing blocks while the work runs: the session sends the response when this task completes.
        /// </summary>
        private async Task<ResponsePDU> AcknowledgeWhenProcessedAsync(SingleDestinationPDU pdu, Task processing)
        {
            var timeout = vMessageAcknowledgementTimeout;
            using (var expiry = new CancellationTokenSource())
            {
                var first = await Task.WhenAny(processing, Task.Delay(timeout, expiry.Token)).ConfigureAwait(false);
                expiry.Cancel();
                if (first != processing)
                {
                    // The work carries on and may still succeed, so a redelivery can be processed twice.
                    _logger.LogWarning(
                        "200028:SMPP {CommandType} inbound message was not processed within {Timeout} ms; rejected with ESME_RX_T_APPN so the SMSC can redeliver it",
                        pdu.Header.CommandType, timeout);
                    ObserveLateFailure(processing, pdu.Header.CommandType);
                    return RejectForRedelivery(pdu);
                }
            }
            if (processing.IsCompletedSuccessfully) { return pdu.CreateDefaultResponse(); }
            LogRejectedMessage(pdu.Header.CommandType,
                processing.Exception?.Flatten().InnerException ?? new TaskCanceledException(processing));
            return RejectForRedelivery(pdu);
        }

        /// <summary>
        /// Logs deferred work that fails after its message was already rejected (timed out, or its handler threw),
        /// so the failure is recorded instead of going unobserved.
        /// </summary>
        private void ObserveLateFailure(Task processing, CommandType commandType)
        {
            if (processing == null) { return; }
            processing.ContinueWith(task =>
                {
                    var failure = task.Exception?.Flatten().InnerException ?? (Exception)new TaskCanceledException(task);
                    // The type only: the receiver's exception may describe the subscriber's message.
                    _logger.LogWarning(
                        "200031:SMPP {CommandType} inbound message processing failed with {ExceptionType} after the message was rejected for redelivery",
                        commandType, failure.GetType().Name);
                },
                CancellationToken.None,
                TaskContinuationOptions.NotOnRanToCompletion | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        private void LogRejectedMessage(CommandType commandType, Exception failure) =>
            // The type only: the receiver's exception may describe the subscriber's message.
            _logger.LogWarning(
                "200029:SMPP {CommandType} inbound message processing failed with {ExceptionType}; rejected with ESME_RX_T_APPN so the SMSC can redeliver it",
                commandType, failure.GetType().Name);

        private static ResponsePDU RejectForRedelivery(SingleDestinationPDU pdu)
        {
            var response = pdu.CreateDefaultResponse();
            response.Header.ErrorCode = SmppErrorCode.ESME_RX_T_APPN;
            return response;
        }

        /// <summary>How a received <c>deliver_sm</c> or <c>data_sm</c> is handled, decided by its <c>esm_class</c>.</summary>
        public enum DeliveryKind
        {
            /// <summary>A message from a subscriber: raises <see cref="MessageReceived"/>.</summary>
            MobileOriginated,
            /// <summary>An SMSC delivery receipt: raises <see cref="MessageDelivered"/>.</summary>
            DeliveryReceipt,
            /// <summary>Any other message type (acknowledgements, intermediate notifications): logged, not raised.</summary>
            Unclassified
        }

        /// <summary>
        /// Classifies a received PDU by its <c>esm_class</c>. Bits 2-5 hold the message type (SMPP v3.4 §5.2.12);
        /// the messaging-mode bits (0-1) and the UDHI and reply-path bits (6-7) don't change it.
        /// </summary>
        public static DeliveryKind ClassifyDelivery(EsmClass esmClass)
        {
            if ((((byte)esmClass) | 0xc3) == 0xc3) return DeliveryKind.MobileOriginated;
            if ((esmClass & EsmClass.DeliveryReceipt) == EsmClass.DeliveryReceipt) return DeliveryKind.DeliveryReceipt;
            return DeliveryKind.Unclassified;
        }

        private void SessionClosedEventHandler(object sender, SmppSessionClosedEventArgs e)
        {
            if (e.Reason != SmppSessionCloseReason.EndSessionCalled)
            {
                //Start timer 
                StartTimer();
            }
            CloseSession();
        }

        private void StartTimer()
        {
            // Only a started client reconnects on its own; a shut-down one must not re-arm.
            if (!vStarted) { return; }
            vTimer.Change(vAutoReconnectDelay, vAutoReconnectDelay);
        }

        private void StopTimer()
        {
            vTimer.Change(Timeout.Infinite, vAutoReconnectDelay);
        }

        void AutoReconnectTimerEventHandler(object state)
        {
            // Read before checking Started, so a shutdown that lands after the check is still detected.
            var shutdownGeneration = Volatile.Read(ref vShutdownGeneration);
            //Do not reconnect if AutoReconnectDalay < 0 or if SmppClient is shutdown
            if (AutoReconnectDelay <= 0 || !Started) { StopTimer(); return; }
            //Stop the timer from raising subsequent events before
            //the current thread exists
            StopTimer();

            int timeOut = 0;
            timeOut = vTimeOut;
            try { Open(timeOut, shutdownGeneration); }
            catch (Exception) {/*Do nothing*/}

            if (vState == SmppConnectionState.Closed && Started)
            { StartTimer(); }
            else
            { StopTimer(); }
        }

        #endregion

        public virtual void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        protected virtual void Dispose(bool disposeManagedResorces)
        {
            try
            {
                Shutdown();
                if (vTimer != null) { vTimer.Dispose(); }
                if (vConnSemaphore != null) { vConnSemaphore.Dispose(); }
            }
            catch { /*Sielent catch*/ }
        }
        #endregion
    }
}
