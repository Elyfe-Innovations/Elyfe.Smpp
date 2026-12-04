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

using JamaaTech.Smpp.Net.Lib.Protocol;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace JamaaTech.Smpp.Net.Client
{
    /// <summary>
    /// Provides data for <see cref="SmppClient.MessageReceived"/>, <see cref="SmppClient.MessageDelivered"/> and <see cref="SmppClient.MessageSent"/> events
    /// </summary>
    public class MessageEventArgs : EventArgs
    {
        #region Variables
        private ShortMessage vShortMessage;
        private List<Task> vAcknowledgements;
        private readonly object vSyncRoot = new object();
        #endregion

        #region Constructors
        /// <summary>
        /// Creates a new instance of <see cref="MessageEventArgs"/>
        /// </summary>
        /// <param name="message">The message associated with the message event</param>
        public MessageEventArgs(ShortMessage message)
        {
            vShortMessage = message;
        }
        #endregion

        #region Properties
        /// <summary>
        /// Gets the message associated with this event
        /// </summary>
        public ShortMessage ShortMessage
        {
            get { return vShortMessage; }
        }
        #endregion

        #region Methods
        /// <summary>
        /// Holds back the SMSC's acknowledgement of a received message until <paramref name="processing"/>
        /// completes. Call it from a <see cref="SmppClient.MessageReceived"/> handler, before the handler returns.
        /// The message is acknowledged when every deferred task succeeds. It is rejected with a temporary
        /// error (<c>ESME_RX_T_APPN</c>), so the SMSC redelivers it, when a task fails or does not finish within
        /// <see cref="SmppClient.MessageAcknowledgementTimeout"/>.
        /// </summary>
        /// <param name="processing">The work that must succeed before the message is acknowledged.</param>
        public void DeferAcknowledgement(Task processing)
        {
            if (processing == null) { throw new ArgumentNullException(nameof(processing)); }
            lock (vSyncRoot)
            {
                (vAcknowledgements ??= new List<Task>()).Add(processing);
            }
        }

        /// <summary>The work the acknowledgement waits for, or <see langword="null"/> when nothing deferred it.</summary>
        internal Task GetDeferredAcknowledgement()
        {
            lock (vSyncRoot)
            {
                return vAcknowledgements == null ? null : Task.WhenAll(vAcknowledgements);
            }
        }
        #endregion
    }

    /// <summary>
    /// Provides data for <see cref="SmppClient.MessagePduSent"/> event
    /// </summary>
    public class MessagePduEventArgs : MessageEventArgs
    {
        #region Variables
        private SendSmPDU vPdu;
        #endregion

        #region Constructors
        /// <summary>
        /// Creates a new instance of <see cref="MessagePduEventArgs"/>
        /// </summary>
        /// <param name="message">The message associated with the message event</param>
        public MessagePduEventArgs(ShortMessage message, SendSmPDU pdu)
            : base(message)
        {
            vPdu = pdu;
        }
        #endregion

        #region Properties        

        /// <summary>
        /// Gets the PDU associated with this event
        /// </summary>
        public SendSmPDU Pdu
        {
            get { return vPdu; }
        }
        #endregion
    }
}
