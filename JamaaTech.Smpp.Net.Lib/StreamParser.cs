/************************************************************************
 * Copyright (C) 2007 Jamaa Technologies
 *
 * This file is part of Jamaa SMPP Library.
 *
 * Jamaa SMPP Library is free software. You can redistribute it and/or modify
 * it under the terms of the Microsoft Reciprocal License (Ms-RL)
 *
 * You should have received a copy of the Microsoft Reciprocal License
 * along with Jamaa SMPP Library; See License.txt for more details.
 *
 * Author: Benedict J. Tesha
 * benedict.tesha@jamaatech.com, www.jamaatech.com
 *
 ************************************************************************/

using System.Threading.Tasks;
using JamaaTech.Smpp.Net.Lib.Logging;
using JamaaTech.Smpp.Net.Lib.Protocol;
using JamaaTech.Smpp.Net.Lib.Networking;
using JamaaTech.Smpp.Net.Lib.Util;
using Microsoft.Extensions.Logging;
using System.Diagnostics;

namespace JamaaTech.Smpp.Net.Lib
{
    /// <summary>
    /// A class that reads underlying TCP/IP byte stream and interpret into pdu's
    /// </summary>
    public class StreamParser : RunningComponent
    {
        private static readonly ILogger Logger = SmppLog.For(typeof(StreamParser));

        #region Variables
        private TcpIpSession vTcpIpSession;
        private PduProcessorCallback vProcessorCallback;
        private IResponseHandler vResponseHandler;
        private SmppEncodingService vSmppEncodingService;
        //--
        private TraceSwitch vTraceSwitch;
        #endregion

        #region Events
        /// <summary>
        /// Raised when a malformed pdu is encountered by the parser.
        /// </summary>
        public event EventHandler<PDUErrorEventArgs> PDUError;
        /// <summary>
        /// Raised when an exception is thrown while a byte stream is being parsed or during pdu creation.
        /// </summary>
        public event EventHandler<ParserExceptionEventArgs> ParserException;
        #endregion

        #region Constructors
        /// <summary>
        /// Creates a new instance of the <see cref="StreamParser"/> class
        /// </summary>
        /// <param name="session">A <see cref="TcpIpSession"/></param>
        /// <param name="responseQueue">A <see cref="ResponseQueue"/> instance to which <see cref="ResponsePDU"/> pdu's are forwarded</param>
        /// <param name="requestProcessor">A callback delegate for processing <see cref="RequestPDU"/> pdu's</param>
        public StreamParser(TcpIpSession session, IResponseHandler responseQueue, PduProcessorCallback requestProcessor, SmppEncodingService smppEncodingService)
        {
            if (session == null) { throw new ArgumentNullException(nameof(session)); }
            if (requestProcessor == null) { throw new ArgumentNullException(nameof(requestProcessor)); }
            if (responseQueue == null) { throw new ArgumentNullException(nameof(responseQueue)); }
            vTcpIpSession = session;
            vProcessorCallback = requestProcessor;
            vResponseHandler = responseQueue;
            vSmppEncodingService = smppEncodingService;
            //--Create and initialize a trace switch
            vTraceSwitch = new TraceSwitch("StreamParserSwitch", "Stream perser switch");
        }
        #endregion

        #region Properties

        #endregion

        #region Methods
        #region Interface Methods
        protected override void InitializeComponent()
        {
            base.InitializeComponent();
        }

        protected override void RunNow()
        {
            while (CanContinue())
            {
                try
                {
                    PDU pdu = WaitPDU();
                    if (pdu is RequestPDU)
                    {
                        Task.Run(() =>
                        {
                            try
                            {
                                vProcessorCallback.Invoke((RequestPDU)pdu);
                            }
                            catch (Exception ex)
                            {
                                Logger.LogError(ex, "Exception in PDU processor callback");
                            }
                        });
                    }
                    else if (pdu is ResponsePDU) { vResponseHandler.Handle(pdu as ResponsePDU); }
                }
                catch (PDUException) { /*Silent catch*/ }
                catch (TcpIpException) { /*Silent catch*/ }
                catch (Exception ex)
                {
                    Logger.LogError(ex, "200015:Unanticipated stream parser exception");
                    if (vTraceSwitch.TraceError)
                    {
                        Trace.WriteLine(string.Format(
                            "200015:Unanticipated stream parser exception:{0};", ex));
                    }
                    // Nothing reads this connection once the loop exits. Report it so the session ends
                    // and the client reconnects, instead of staying bound while the SMSC's messages queue.
                    HandleException(ex);
                    return;
                }
            }
        }

        #endregion

        #region Helper Methods
        private PDU WaitPDU()
        {
            PDUHeader header = null;
            PDU pdu = null;
            byte[] bodyBytes = null;
            byte[] headerBytes = null;
            //--
            try { headerBytes = ReadHeaderBytes(); }
            catch (TcpIpException tcpIp_ex_1)
            {
                Logger.LogError(tcpIp_ex_1, "200010:TCP/IP exception encountered while reading pdu header bytes");
                if (vTraceSwitch.TraceInfo)
                {
                    Trace.WriteLine(string.Format(
                        "200010:TCP/IP Exception encountered while reading pdu header bytes:{0};",
                        tcpIp_ex_1.Message));
                }
                HandleException(tcpIp_ex_1); throw;
            }
            //--
            header = PDUHeader.Parse(new ByteBuffer(headerBytes), vSmppEncodingService);
            if (Logger.IsEnabled(LogLevel.Trace))
                Logger.LogTrace("PDU header: {PduHeader}", LoggingExtensions.DumpString(header, vSmppEncodingService));

            try { pdu = PDU.CreatePDU(header, vSmppEncodingService); }
            catch (InvalidPDUCommandException inv_ex)
            {
                ByteBuffer iBuffer = new ByteBuffer((int)header.CommandLength);
                iBuffer.Append(header.GetBytes(vSmppEncodingService));
                if (header.CommandLength > 16)
                {
                    try { iBuffer.Append(ReadBodyBytes((int)header.CommandLength - 16)); }
                    catch (TcpIpException tcpIp_ex_3) { HandleException(tcpIp_ex_3); }
                }
                Logger.LogWarning("200011:Invalid PDU command type: 0x{CommandId:X8} ({CommandLength} bytes)",
                    (uint)header.CommandType, header.CommandLength);
                if (Logger.IsEnabled(LogLevel.Debug)) Logger.LogDebug("200011:Invalid PDU: {Pdu}", iBuffer.DumpString());
                if (vTraceSwitch.TraceWarning)
                {
                    Trace.WriteLine(string.Format(
                        "200011:Invalid PDU command type:{0};", iBuffer.DumpString()));
                }
                RaisePduErrorEvent(inv_ex, iBuffer.ToBytes(), header, null);
                throw;
            }
            //--
            try { bodyBytes = ReadBodyBytes((int)header.CommandLength - 16); }
            catch (TcpIpException tpcIp_ex_2)
            {
                Logger.LogError(tpcIp_ex_2, "200012:TCP/IP exception encountered while reading pdu body bytes");
                if (vTraceSwitch.TraceInfo)
                {
                    Trace.WriteLine(string.Format(
                        "200012:TCP/IP Exception encountered while reading pdu body bytes:{0};",
                        tpcIp_ex_2.Message));
                }
                HandleException(tpcIp_ex_2); throw;
            }
            //--
            try { pdu.SetBodyData(new ByteBuffer(bodyBytes)); }
            catch (PDUException pdu_ex)
            {
                ByteBuffer pBuffer = new ByteBuffer((int)header.CommandLength);
                pBuffer.Append(headerBytes);
                pBuffer.Append(bodyBytes);
                RaisePduErrorEvent(pdu_ex, pBuffer.ToBytes(), header, pdu);
                Logger.LogWarning(pdu_ex, "200013:Malformed PDU body received: {CommandType} ({CommandLength} bytes)",
                    header.CommandType, header.CommandLength);
                if (Logger.IsEnabled(LogLevel.Debug)) Logger.LogDebug("200013:Malformed PDU: {Pdu}", pBuffer.DumpString());
                if (vTraceSwitch.TraceWarning)
                {
                    Trace.WriteLine(string.Format(
                        "200013:Malformed PDU body received:{0} {1};", pBuffer.DumpString(), pdu_ex.Message));
                }
                throw;
            }
            return pdu;
        }

        private byte[] ReadHeaderBytes()
        {
            return WaitBytes(16);
        }

        private byte[] ReadBodyBytes(int length)
        {
            return WaitBytes(length);
        }

        private byte[] WaitBytes(int length)
        {
            byte[] bytes = new byte[length];
            int remaining = length;
            int received = 0;
            while (remaining > 0)
            {
                int receiveCount = vTcpIpSession.Receive(bytes, received, remaining);
                if (receiveCount == 0)
                    Logger.LogWarning("200014:TCP/IP receive operation returned zero bytes");

                if (receiveCount == 0 && vTraceSwitch.TraceWarning)
                { Trace.WriteLine("200014:TCP/IP receive operation returned zero bytes;"); }
                received += receiveCount;
                remaining = length - received;
            }
            return bytes;
        }

        private void HandleException(Exception ex)
        {
            RaiseParserExceptionEvent(ex);
            StopOnNextCycle();
        }

        private void RaisePduErrorEvent(PDUException exception, byte[] byteDump, PDUHeader header, PDU pdu)
        {
            // Read the event once: a session tearing down unsubscribes concurrently.
            var handlers = PDUError;
            if (handlers == null) { return; }
            PDUErrorEventArgs e = new PDUErrorEventArgs(exception, byteDump, header, pdu);
            foreach (EventHandler<PDUErrorEventArgs> del in handlers.GetInvocationList())
            {
                Task.Run(() =>
                {
                    try
                    {
                        del.Invoke(this, e);
                    }
                    catch (Exception ex)
                    {
                        Logger.LogError(ex, "Exception in PDUError event handler");
                    }
                });
            }
        }

        private void RaiseParserExceptionEvent(Exception exception)
        {
            // Read the event once: a session tearing down unsubscribes between a null check and a
            // second read, which threw NullReferenceException and killed the reader (Platform#1361).
            var handlers = ParserException;
            if (handlers == null) { return; }
            ParserExceptionEventArgs e = new ParserExceptionEventArgs(exception);
            foreach (EventHandler<ParserExceptionEventArgs> del in handlers.GetInvocationList())
            {
                Task.Run(() =>
                {
                    try
                    {
                        del.Invoke(this, e);
                    }
                    catch (Exception ex)
                    {
                        Logger.LogError(ex, "Exception in ParserException event handler");
                    }
                });
            }
        }

        #endregion
        #endregion
    }
}
