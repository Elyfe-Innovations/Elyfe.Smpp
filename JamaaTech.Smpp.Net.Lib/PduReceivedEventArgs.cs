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

using JamaaTech.Smpp.Net.Lib.Protocol;

namespace JamaaTech.Smpp.Net.Lib;

public class PduReceivedEventArgs : EventArgs
{
  #region Variables

  private RequestPDU vRequest;
  private ResponsePDU vResponse;

  #endregion

  #region Constructors

  public PduReceivedEventArgs(RequestPDU request)
  {
    vRequest = request;
  }

  #endregion

  #region Properties

  public RequestPDU Request => vRequest;

  public ResponsePDU Response
  {
    get => vResponse;
    set => vResponse = value;
  }

  /// <summary>
  /// A response to send when it completes, instead of <see cref="Response"/>. The session sends it from a
  /// continuation, so no thread waits for it. A faulted task, or a null result, is answered with
  /// <c>ESME_RX_T_APPN</c> so the peer can redeliver the request.
  /// </summary>
  public Task<ResponsePDU> DeferredResponse { get; set; }

  #endregion
}