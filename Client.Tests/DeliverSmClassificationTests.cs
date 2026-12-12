using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using JamaaTech.Smpp.Net.Client;
using JamaaTech.Smpp.Net.Lib;
using JamaaTech.Smpp.Net.Lib.Protocol;
using JamaaTech.Smpp.Net.Lib.Protocol.Tlv;
using JamaaTech.Smpp.Net.Lib.Util;
using Microsoft.Extensions.Logging;

namespace Elyfe.Smpp.Client.Tests;

/// <summary>
/// How <see cref="SmppClient"/> sorts what an SMSC pushes to it. A real client binds to a fake SMSC over
/// loopback TCP, which then sends <c>deliver_sm</c> and <c>data_sm</c> PDUs the way a carrier does.
/// </summary>
public class DeliverSmClassificationTests
{
    private const string Subscriber = "231000000001";
    private const string ShortCode = "4646";
    private const string CodeText = "MILPROMO42";

    [Theory]
    [InlineData(0x00)] // default
    [InlineData(0x01)] // datagram mode
    [InlineData(0x02)] // forward mode
    [InlineData(0x03)] // store and forward
    [InlineData(0x40)] // UDHI: a concatenated message part
    [InlineData(0x80)] // reply path
    [InlineData(0xC3)]
    public void Default_message_type_is_mobile_originated(byte esmClass) =>
        Assert.Equal(SmppClient.DeliveryKind.MobileOriginated, SmppClient.ClassifyDelivery((EsmClass)esmClass));

    [Theory]
    [InlineData(0x04)]
    [InlineData(0x44)]
    public void Receipt_message_type_is_a_delivery_receipt(byte esmClass) =>
        Assert.Equal(SmppClient.DeliveryKind.DeliveryReceipt, SmppClient.ClassifyDelivery((EsmClass)esmClass));

    [Theory]
    [InlineData(0x08)] // SME delivery acknowledgement
    [InlineData(0x10)] // manual/user acknowledgement
    [InlineData(0x18)] // conversation abort
    [InlineData(0x20)] // intermediate delivery notification
    public void Other_message_types_are_unclassified(byte esmClass) =>
        Assert.Equal(SmppClient.DeliveryKind.Unclassified, SmppClient.ClassifyDelivery((EsmClass)esmClass));

    public static TheoryData<byte> EveryEsmClass()
    {
        var data = new TheoryData<byte>();
        for (var value = 0; value <= byte.MaxValue; value++)
            data.Add((byte)value);
        return data;
    }

    [Theory]
    [MemberData(nameof(EveryEsmClass))]
    public void Classification_matches_the_previous_dispatch_for_every_esm_class(byte esmClass)
    {
        // The rules the client used before unclassified PDUs were logged.
        var previous = (esmClass | 0xC3) == 0xC3
            ? SmppClient.DeliveryKind.MobileOriginated
            : (esmClass & 0x04) == 0x04
                ? SmppClient.DeliveryKind.DeliveryReceipt
                : SmppClient.DeliveryKind.Unclassified;
        Assert.Equal(previous, SmppClient.ClassifyDelivery((EsmClass)esmClass));
    }

    [Theory]
    [InlineData(EsmClass.Default)]
    [InlineData(EsmClass.DeliveryReceipt)]
    public async Task Debug_logging_keeps_inbound_content_and_addresses_private(EsmClass kind)
    {
        await using var harness = await Harness.StartAsync();
        var response = await harness.Smsc.PushAsync(CommandType.DeliverSm, kind, CodeText);
        Assert.Equal(SmppErrorCode.ESME_ROK, response.Header.ErrorCode);
        Assert.Contains(harness.Logs.Entries, entry => entry.Level == LogLevel.Debug);
        Assert.All(harness.Logs.Entries, entry =>
        {
            Assert.DoesNotContain(Subscriber, entry.Message);
            Assert.DoesNotContain(CodeText, entry.Message);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failed_send_reports_the_original_error_without_serializing_a_second_time(bool asynchronous)
    {
        await using var harness = await Harness.StartAsync();
        var pdu = new FailedSubmission();
        IOException error;
        if (asynchronous)
            error = await Assert.ThrowsAsync<IOException>(() => harness.Client.SendPduAsync(pdu, 500));
        else
            error = Assert.Throws<IOException>(() => harness.Client.SendPdu(pdu, 500));
        Assert.Same(pdu.Failure, error);
        Assert.Equal(1, pdu.Attempts);
    }

    private sealed class FailedSubmission : SubmitSm
    {
        public FailedSubmission() : base(new SmppEncodingService()) { }
        public int Attempts { get; private set; }
        public IOException Failure { get; } = new IOException("Serialization failed.");
        public override byte[] GetBytes()
        {
            if (++Attempts == 1) throw Failure;
            throw new InvalidOperationException("The send path tried to rebuild a failed packet for logging.");
        }
    }

    [Fact]
    public async Task A_deliver_sm_from_a_subscriber_raises_MessageReceived()
    {
        await using var harness = await Harness.StartAsync();

        var response = await harness.Smsc.PushAsync(CommandType.DeliverSm, EsmClass.Default, CodeText);

        Assert.Equal(SmppErrorCode.ESME_ROK, response.Header.ErrorCode);
        var received = await harness.NextReceivedAsync();
        Assert.Equal(CodeText, received.Text);
        Assert.Equal(Subscriber, received.SourceAddress);
        Assert.Equal(ShortCode, received.DestinationAddress);
        Assert.Empty(harness.Delivered);
    }

    [Fact]
    public async Task A_data_sm_from_a_subscriber_raises_MessageReceived()
    {
        await using var harness = await Harness.StartAsync();

        var response = await harness.Smsc.PushAsync(CommandType.DataSm, EsmClass.Default, CodeText);

        Assert.Equal(SmppErrorCode.ESME_ROK, response.Header.ErrorCode);
        var received = await harness.NextReceivedAsync();
        Assert.Equal(CodeText, received.Text);
        Assert.Equal(ShortCode, received.DestinationAddress);
    }

    [Fact]
    public async Task A_delivery_receipt_raises_MessageDelivered_not_MessageReceived()
    {
        await using var harness = await Harness.StartAsync();

        var response = await harness.Smsc.PushAsync(CommandType.DeliverSm, EsmClass.DeliveryReceipt, "id:1 stat:DELIVRD");

        Assert.Equal(SmppErrorCode.ESME_ROK, response.Header.ErrorCode);
        await harness.WaitUntilAsync(() => !harness.Delivered.IsEmpty);
        Assert.Empty(harness.Received);
    }

    [Fact]
    public async Task Deferred_receipt_waits_for_all_handlers_before_success()
    {
        var recorded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var processed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var harness = await Harness.StartAsync(onDelivered: (_, e) =>
        {
            e.DeferAcknowledgement(recorded.Task);
            e.DeferAcknowledgement(processed.Task);
        });

        var push = harness.Smsc.PushAsync(CommandType.DeliverSm, EsmClass.DeliveryReceipt, "id:1 stat:DELIVRD");
        await harness.WaitUntilAsync(() => !harness.Delivered.IsEmpty);
        recorded.SetResult();
        Assert.NotSame(push, await Task.WhenAny(push, Task.Delay(300)));
        processed.SetResult();
        Assert.Equal(SmppErrorCode.ESME_ROK, (await push).Header.ErrorCode);
        Assert.Empty(harness.Received);
    }

    [Theory]
    [InlineData("throw")]
    [InlineData("fault")]
    [InlineData("timeout")]
    [InlineData("cancel")]
    public async Task Unprocessed_receipts_request_redelivery_without_logging_content(string failure)
    {
        var processing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var harness = await Harness.StartAsync(acknowledgementTimeout: 300, onDelivered: (_, e) =>
        {
            var error = new InvalidOperationException($"receipt contained {Subscriber} {CodeText}");
            if (failure == "throw") throw error;
            if (failure == "fault") processing.SetException(error);
            if (failure == "cancel") processing.SetCanceled();
            e.DeferAcknowledgement(processing.Task);
        });

        var response = await harness.Smsc.PushAsync(CommandType.DeliverSm, EsmClass.DeliveryReceipt, CodeText);
        Assert.Equal(SmppErrorCode.ESME_RX_T_APPN, response.Header.ErrorCode);
        processing.TrySetResult();
        harness.AssertNoLogAboveDebugContains(Subscriber, CodeText);
    }

    [Fact]
    public async Task An_unsubscribed_receipt_keeps_the_default_acknowledgement()
    {
        await using var harness = await Harness.StartAsync(subscribe: false);
        var response = await harness.Smsc.PushAsync(CommandType.DeliverSm, EsmClass.DeliveryReceipt, "id:1 stat:DELIVRD");
        Assert.Equal(SmppErrorCode.ESME_ROK, response.Header.ErrorCode);
    }

    [Fact]
    public async Task An_unclassified_deliver_sm_is_acknowledged_and_logged_without_its_content()
    {
        await using var harness = await Harness.StartAsync();

        var response = await harness.Smsc.PushAsync(CommandType.DeliverSm, (EsmClass)0x20, CodeText);

        Assert.Equal(SmppErrorCode.ESME_ROK, response.Header.ErrorCode);
        var warning = await harness.WaitForLogAsync(entry => entry.Message.StartsWith("200024:"));
        Assert.Equal(LogLevel.Warning, warning.Level);
        Assert.Contains("0x20", warning.Message);
        Assert.Contains("DeliverSm", warning.Message);
        Assert.Empty(harness.Received);
        Assert.Empty(harness.Delivered);
        harness.AssertNoLogAboveDebugContains(Subscriber, CodeText);
    }

    [Fact]
    public async Task A_subscriber_message_with_no_handler_attached_is_rejected_for_redelivery()
    {
        await using var harness = await Harness.StartAsync(subscribe: false);

        var response = await harness.Smsc.PushAsync(CommandType.DeliverSm, EsmClass.Default, CodeText);

        // A temporary error, so the SMSC retries (on another bind) instead of the message being lost.
        Assert.Equal(SmppErrorCode.ESME_RX_T_APPN, response.Header.ErrorCode);
        var warning = await harness.WaitForLogAsync(entry => entry.Message.StartsWith("200025:"));
        Assert.Equal(LogLevel.Warning, warning.Level);
        harness.AssertNoLogAboveDebugContains(Subscriber, CodeText);
    }

    [Fact]
    public async Task A_deferred_subscriber_message_is_acknowledged_only_after_its_processing_succeeds()
    {
        var processing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var harness = await Harness.StartAsync(onReceived: (_, e) => e.DeferAcknowledgement(processing.Task));

        var push = harness.Smsc.PushAsync(CommandType.DeliverSm, EsmClass.Default, CodeText);

        // The SMSC must not hear back while the message is still being recorded.
        Assert.NotSame(push, await Task.WhenAny(push, Task.Delay(300)));
        processing.SetResult();
        var response = await push;
        Assert.Equal(SmppErrorCode.ESME_ROK, response.Header.ErrorCode);
    }

    [Fact]
    public async Task A_deferred_subscriber_message_whose_processing_fails_is_rejected_for_redelivery()
    {
        await using var harness = await Harness.StartAsync(onReceived: (_, e) =>
            e.DeferAcknowledgement(Task.FromException(new InvalidOperationException($"route failed for {Subscriber}"))));

        var response = await harness.Smsc.PushAsync(CommandType.DeliverSm, EsmClass.Default, CodeText);

        Assert.Equal(SmppErrorCode.ESME_RX_T_APPN, response.Header.ErrorCode);
        var warning = await harness.WaitForLogAsync(entry => entry.Message.StartsWith("200029:"));
        Assert.Equal(LogLevel.Warning, warning.Level);
        Assert.Contains(nameof(InvalidOperationException), warning.Message);
        harness.AssertNoLogAboveDebugContains(Subscriber, CodeText);
    }

    [Fact]
    public async Task A_deferred_subscriber_message_that_outlives_the_timeout_is_rejected_for_redelivery()
    {
        var never = new TaskCompletionSource();
        await using var harness = await Harness.StartAsync(
            onReceived: (_, e) => e.DeferAcknowledgement(never.Task), acknowledgementTimeout: 200);

        var response = await harness.Smsc.PushAsync(CommandType.DeliverSm, EsmClass.Default, CodeText);

        Assert.Equal(SmppErrorCode.ESME_RX_T_APPN, response.Header.ErrorCode);
        var warning = await harness.WaitForLogAsync(entry => entry.Message.StartsWith("200028:"));
        Assert.Equal(LogLevel.Warning, warning.Level);
        harness.AssertNoLogAboveDebugContains(Subscriber, CodeText);
    }

    [Fact]
    public async Task Deferred_work_that_fails_after_its_message_timed_out_is_still_logged()
    {
        var late = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var harness = await Harness.StartAsync(
            onReceived: (_, e) => e.DeferAcknowledgement(late.Task), acknowledgementTimeout: 200);

        var response = await harness.Smsc.PushAsync(CommandType.DeliverSm, EsmClass.Default, CodeText);
        Assert.Equal(SmppErrorCode.ESME_RX_T_APPN, response.Header.ErrorCode);
        late.SetException(new InvalidOperationException($"route failed for {Subscriber}"));

        var warning = await harness.WaitForLogAsync(entry => entry.Message.StartsWith("200031:"));
        Assert.Contains(nameof(InvalidOperationException), warning.Message);
        harness.AssertNoLogAboveDebugContains(Subscriber, CodeText);
    }

    [Fact]
    public async Task Deferred_work_that_fails_after_its_handler_threw_is_still_logged()
    {
        var late = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var harness = await Harness.StartAsync(onReceived: (_, e) =>
        {
            e.DeferAcknowledgement(late.Task);
            throw new InvalidOperationException("handler failed");
        });

        var response = await harness.Smsc.PushAsync(CommandType.DeliverSm, EsmClass.Default, CodeText);
        Assert.Equal(SmppErrorCode.ESME_RX_T_APPN, response.Header.ErrorCode);
        late.SetException(new TimeoutException());

        var warning = await harness.WaitForLogAsync(entry => entry.Message.StartsWith("200031:"));
        Assert.Contains(nameof(TimeoutException), warning.Message);
    }

    [Fact]
    public async Task A_subscriber_message_without_a_deferral_is_acknowledged_when_the_handler_returns()
    {
        await using var harness = await Harness.StartAsync(onReceived: (_, _) => { });

        var response = await harness.Smsc.PushAsync(CommandType.DeliverSm, EsmClass.Default, CodeText);

        Assert.Equal(SmppErrorCode.ESME_ROK, response.Header.ErrorCode);
    }

    [Fact]
    public async Task A_subscriber_message_whose_handler_throws_is_rejected_for_redelivery()
    {
        await using var harness = await Harness.StartAsync(onReceived: (_, _) =>
            throw new InvalidOperationException($"handler failed for {Subscriber}"));

        var response = await harness.Smsc.PushAsync(CommandType.DeliverSm, EsmClass.Default, CodeText);

        Assert.Equal(SmppErrorCode.ESME_RX_T_APPN, response.Header.ErrorCode);
        var warning = await harness.WaitForLogAsync(entry => entry.Message.StartsWith("200029:"));
        Assert.Contains(nameof(InvalidOperationException), warning.Message);
        harness.AssertNoLogAboveDebugContains(Subscriber, CodeText);
    }

    [Fact]
    public async Task Deferring_after_the_handler_returns_is_refused_instead_of_silently_acknowledging()
    {
        var late = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handlerReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var harness = await Harness.StartAsync(onReceived: (_, e) =>
        {
            // An async void handler defers after its first await, when the response is already decided.
            _ = Task.Run(async () =>
            {
                await handlerReturned.Task;
                try { e.DeferAcknowledgement(Task.CompletedTask); late.SetResult(null); }
                catch (Exception ex) { late.SetResult(ex); }
            });
        });

        var response = await harness.Smsc.PushAsync(CommandType.DeliverSm, EsmClass.Default, CodeText);
        handlerReturned.SetResult();

        Assert.Equal(SmppErrorCode.ESME_ROK, response.Header.ErrorCode);
        Assert.IsType<InvalidOperationException>(await late.Task.WaitAsync(TimeSpan.FromSeconds(4)));
    }

    [Fact]
    public async Task Slow_deferred_messages_do_not_hold_a_thread_each_while_they_wait()
    {
        // Twice as many pending messages as worker threads: a blocking wait per message would stall the
        // pool until each timed out; continuations acknowledge all of them as soon as their work completes.
        ThreadPool.GetMinThreads(out var workers, out _);
        var count = Math.Max(16, workers * 2);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deferred = 0;
        await using var harness = await Harness.StartAsync(onReceived: (_, e) =>
        {
            Interlocked.Increment(ref deferred);
            e.DeferAcknowledgement(release.Task);
        }, acknowledgementTimeout: 30_000);

        var responses = Enumerable.Range(0, count)
            .Select(_ => harness.Smsc.PushAsync(CommandType.DeliverSm, EsmClass.Default, CodeText))
            .ToArray();
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (Volatile.Read(ref deferred) < count && DateTime.UtcNow < deadline) { await Task.Delay(20); }
        Assert.Equal(count, Volatile.Read(ref deferred));

        release.SetResult();
        var all = await Task.WhenAll(responses).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.All(all, r => Assert.Equal(SmppErrorCode.ESME_ROK, r.Header.ErrorCode));
    }

    [Fact]
    public async Task A_reader_failure_ends_the_session_instead_of_leaving_it_bound_and_unread()
    {
        // A command_length below the 16-byte header makes the reader fail outside its TCP and PDU error
        // handling. The reader used to exit and leave the bind open with nobody reading the SMSC's messages
        // until a keep-alive timed out (Platform#1361).
        await using var harness = await Harness.StartAsync();

        await harness.Smsc.WriteRawAsync([0, 0, 0, 8, 0, 0, 0, 0x15, 0, 0, 0, 0, 0, 0, 0, 1]);

        Assert.True(await harness.Smsc.Ended.WaitAsync(TimeSpan.FromSeconds(4)).ContinueWith(t => t.IsCompletedSuccessfully),
            "The session stayed bound after its reader failed.");
    }

    [Fact]
    public async Task A_reader_failure_right_after_the_bind_response_does_not_leave_a_bound_session_unread()
    {
        // The reader can fail between the bind response and the session becoming alive, when ending the
        // session used to be ignored: the client reported Connected with nothing reading the SMSC. Racy by
        // nature, so repeat it; either ordering must end the session.
        for (var attempt = 0; attempt < 50; attempt++)
        {
            await using var smsc = new FakeSmsc();
            var client = new SmppClient
            {
                AutoReconnectDelay = 60_000,
                Properties =
                {
                    Host = "127.0.0.1",
                    Port = (ushort)smsc.Port,
                    SystemId = "esme",
                    Password = "pw",
                    SystemType = "",
                    InterfaceVersion = InterfaceVersion.v34
                }
            };
            try
            {
                var connect = Task.Run(() => client.ForceConnect(5000));
                await smsc.RespondToBindAsync(await smsc.AcceptBindRequestAsync());
                // A command_length below the 16-byte header fails the reader outside its TCP and PDU handling.
                await smsc.WriteRawAsync([0, 0, 0, 8, 0, 0, 0, 0x15, 0, 0, 0, 0, 0, 0, 0, 1]);

                try { await connect; } catch (SmppBindException) { /* failed while binding: the session is gone */ }
                Assert.True(await smsc.SessionEndsAsync(TimeSpan.FromSeconds(5)),
                    $"Attempt {attempt}: the session stayed bound after its reader failed.");
            }
            finally
            {
                client.Dispose();
            }
        }
    }

    [Fact]
    public async Task A_client_shut_down_while_binding_closes_the_session_it_opens()
    {
        // The SMS connector replaced a just-started client before its first bind finished. The old client
        // then bound with no handlers and acknowledged every message the SMSC sent it, losing them (#1152).
        await using var smsc = new FakeSmsc();
        var logs = new CapturingLoggerFactory();
        var client = new SmppClient(logs)
        {
            AutoReconnectDelay = 60_000,
            Properties =
            {
                Host = "127.0.0.1",
                Port = (ushort)smsc.Port,
                SystemId = "esme",
                Password = "pw",
                SystemType = "",
                InterfaceVersion = InterfaceVersion.v34
            }
        };
        try
        {
            client.Start();
            var bind = await smsc.AcceptBindRequestAsync();
            client.Shutdown();
            await smsc.RespondToBindAsync(bind);

            Assert.True(await smsc.SessionEndsAsync(TimeSpan.FromSeconds(5)), "The late bind was left open.");
            Assert.Equal(JamaaTech.Smpp.Net.Client.SmppConnectionState.Closed, client.ConnectionState);
            Assert.Contains(logs.Entries, entry => entry.Level == LogLevel.Warning && entry.Message.StartsWith("200026:"));
        }
        finally
        {
            client.Dispose();
        }
    }

    [Theory]
    [InlineData(true, CommandType.BindReceiver, false)]
    [InlineData(true, CommandType.BindReceiver, true)]
    [InlineData(false, CommandType.BindTransceiver, false)]
    [InlineData(false, CommandType.BindTransceiver, true)]
    public async Task A_session_that_binds_but_fails_to_initialise_is_ended_not_left_open(
        bool separateConnections, CommandType bindCommand, bool stateHandlerThrows)
    {
        // The SMSC can accept a bind that the client then fails to set up: a keep-alive under 1000 ms is
        // rejected by EnquireLinkInterval. With separate connections the bound receiver stayed open with
        // no owner, even past Shutdown, accepting the SMSC's messages and receipts.
        await using var smsc = new FakeSmsc();
        var client = new SmppClient
        {
            AutoReconnectDelay = 60_000,
            KeepAliveInterval = 500,
            Properties =
            {
                Host = "127.0.0.1",
                Port = (ushort)smsc.Port,
                SystemId = "esme",
                Password = "pw",
                SystemType = "",
                InterfaceVersion = InterfaceVersion.v34,
                UseSeparateConnections = separateConnections
            }
        };
        var states = new ConcurrentQueue<JamaaTech.Smpp.Net.Client.SmppConnectionState>();
        client.ConnectionStateChanged += (_, e) =>
        {
            states.Enqueue(e.CurrentState);
            // A subscriber that fails on Closed must neither keep the session open nor mask the bind failure.
            if (stateHandlerThrows && e.CurrentState == JamaaTech.Smpp.Net.Client.SmppConnectionState.Closed)
                throw new InvalidOperationException("subscriber failure");
        };
        try
        {
            var connect = Task.Run(() => client.ForceConnect(5000));
            await smsc.RespondToBindAsync(await smsc.AcceptBindRequestAsync(bindCommand));

            await Assert.ThrowsAsync<ArgumentException>(() => connect);
            Assert.True(await smsc.SessionEndsAsync(TimeSpan.FromSeconds(5)), "The bound session was left open.");
            Assert.Equal(JamaaTech.Smpp.Net.Client.SmppConnectionState.Closed, client.ConnectionState);
            // Closed is reported once: ending the abandoned session must not raise a second Closed.
            Assert.Equal(
                [JamaaTech.Smpp.Net.Client.SmppConnectionState.Connecting, JamaaTech.Smpp.Net.Client.SmppConnectionState.Closed],
                states);
        }
        finally
        {
            client.Dispose();
        }
    }

    /// <summary>A real <see cref="SmppClient"/> bound as a transceiver to a <see cref="FakeSmsc"/>.</summary>
    private sealed class Harness : IAsyncDisposable
    {
        private readonly SmppClient _client;

        private Harness(SmppClient client, FakeSmsc smsc, CapturingLoggerFactory logs, bool subscribe,
            EventHandler<MessageEventArgs>? onReceived)
        {
            _client = client;
            Smsc = smsc;
            Logs = logs;
            if (!subscribe)
                return;
            client.MessageReceived += (_, e) => Received.Enqueue((TextMessage)e.ShortMessage);
            if (onReceived is not null)
                client.MessageReceived += onReceived;
            client.MessageDelivered += (_, e) => Delivered.Enqueue((TextMessage)e.ShortMessage);
        }

        public SmppClient Client => _client;
        public FakeSmsc Smsc { get; }
        public CapturingLoggerFactory Logs { get; }
        public ConcurrentQueue<TextMessage> Received { get; } = new();
        public ConcurrentQueue<TextMessage> Delivered { get; } = new();

        public static async Task<Harness> StartAsync(bool subscribe = true,
            EventHandler<MessageEventArgs>? onReceived = null, int acknowledgementTimeout = 10000,
            EventHandler<MessageEventArgs>? onDelivered = null)
        {
            var smsc = new FakeSmsc();
            var logs = new CapturingLoggerFactory();
            var client = new SmppClient(logs)
            {
                AutoReconnectDelay = 0,
                MessageAcknowledgementTimeout = acknowledgementTimeout,
                Properties =
                {
                    Host = "127.0.0.1",
                    Port = (ushort)smsc.Port,
                    SystemId = "esme",
                    Password = "pw",
                    SystemType = "",
                    InterfaceVersion = InterfaceVersion.v34,
                    DefaultServiceType = ServiceType.DEFAULT,
                    DefaultEncoding = DataCoding.SMSCDefault
                }
            };
            var harness = new Harness(client, smsc, logs, subscribe, onReceived);
            if (onDelivered is not null)
                client.MessageDelivered += onDelivered;
            var bound = smsc.AcceptBindAsync();
            await Task.Run(() => client.ForceConnect(5000));
            await bound;
            Assert.Equal(JamaaTech.Smpp.Net.Client.SmppConnectionState.Connected, client.ConnectionState);
            return harness;
        }

        public async Task<TextMessage> NextReceivedAsync()
        {
            await WaitUntilAsync(() => !Received.IsEmpty);
            Received.TryDequeue(out var message);
            return message!;
        }

        public async Task<CapturedLog> WaitForLogAsync(Func<CapturedLog, bool> match)
        {
            CapturedLog? found = null;
            await WaitUntilAsync(() => (found = Logs.Entries.FirstOrDefault(match)) is not null);
            return found!;
        }

        public void AssertNoLogAboveDebugContains(params string[] secrets)
        {
            foreach (var entry in Logs.Entries.Where(e => e.Level > LogLevel.Debug))
            foreach (var secret in secrets)
                Assert.DoesNotContain(secret, entry.Message);
        }

        public async Task WaitUntilAsync(Func<bool> condition)
        {
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (!condition())
            {
                Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for the SMPP client.");
                await Task.Delay(20);
            }
        }

        public async ValueTask DisposeAsync()
        {
            _client.Shutdown();
            await Smsc.DisposeAsync();
        }
    }

    /// <summary>
    /// Just enough of an SMSC: accepts one transceiver bind, answers enquire_link, and pushes
    /// deliver_sm / data_sm PDUs, returning the client's response to each.
    /// </summary>
    internal sealed class FakeSmsc : IAsyncDisposable
    {
        private readonly SmppEncodingService _encoding = new();
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly ConcurrentDictionary<uint, TaskCompletionSource<PDU>> _pending = new();
        private readonly CancellationTokenSource _stop = new();
        private readonly SemaphoreSlim _writeLock = new(1, 1);
        private TcpClient? _connection;
        private NetworkStream? _stream;
        private Task? _reader;
        private uint _sequence = 1000;

        public int Submissions { get; private set; }

        public FakeSmsc() => _listener.Start();

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        /// <summary>Completes when the client unbinds or drops the connection after the bind.</summary>
        public Task Ended => _ended.Task;

        private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task WriteRawAsync(byte[] bytes) => await _stream!.WriteAsync(bytes, _stop.Token);

        public async Task AcceptBindAsync()
        {
            await RespondToBindAsync(await AcceptBindRequestAsync());
            _reader = Task.Run(ReadLoopAsync);
        }

        /// <summary>Accepts the connection and reads the bind, leaving it unanswered.</summary>
        public async Task<PDU> AcceptBindRequestAsync(CommandType expected = CommandType.BindTransceiver)
        {
            _connection = await _listener.AcceptTcpClientAsync(_stop.Token);
            _stream = _connection.GetStream();
            var bind = await ReadAsync(_stop.Token);
            Assert.Equal(expected, bind.Header.CommandType);
            return bind;
        }

        public async Task RespondToBindAsync(PDU bind)
        {
            var command = bind.Header.CommandType switch
            {
                CommandType.BindReceiver => CommandType.BindReceiverResp,
                CommandType.BindTransmitter => CommandType.BindTransmitterResp,
                _ => CommandType.BindTransceiverResp
            };
            var resp = (BindResponse)PDU.CreatePDU(new PDUHeader(command, bind.Header.SequenceNumber), _encoding);
            resp.SystemID = "FakeSMSC";
            await WriteAsync(resp);
        }

        /// <summary>True when the client unbinds or drops the connection within the timeout.</summary>
        public async Task<bool> SessionEndsAsync(TimeSpan timeout)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            deadline.CancelAfter(timeout);
            try
            {
                while (true)
                {
                    var pdu = await ReadAsync(deadline.Token);
                    if (pdu.Header.CommandType == CommandType.UnBind)
                        return true;
                    if (pdu is RequestPDU request)
                        await WriteAsync(request.CreateDefaultResponse());
                }
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch (Exception exception) when (exception is IOException or EndOfStreamException)
            {
                return true;
            }
        }

        public async Task<PDU> PushAsync(CommandType command, EsmClass esmClass, string text)
        {
            var sequence = Interlocked.Increment(ref _sequence);
            var pdu = (SingleDestinationPDU)PDU.CreatePDU(new PDUHeader(command, sequence), _encoding);
            pdu.EsmClass = esmClass;
            pdu.SourceAddress.Address = Subscriber;
            pdu.DestinationAddress.Address = ShortCode;
            if (pdu is DataSm)
            {
                // data_sm has no short_message field: the text travels in the message_payload TLV.
                var payload = _encoding.GetBytesFromString(text, DataCoding.ASCII);
                pdu.Tlv.Add(new Tlv(Tag.message_payload, (ushort)payload.Length, payload));
                pdu.DataCoding = DataCoding.ASCII;
            }
            else
            {
                pdu.SetMessageText(text, DataCoding.ASCII);
            }
            var response = new TaskCompletionSource<PDU>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending[sequence] = response;
            await WriteAsync(pdu);
            return await response.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }

        private async Task ReadLoopAsync()
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    var pdu = await ReadAsync(_stop.Token);
                    if (pdu.Header.CommandType == CommandType.UnBind)
                    {
                        _ended.TrySetResult();
                        await WriteAsync(((RequestPDU)pdu).CreateDefaultResponse());
                    }
                    else if (pdu is SubmitSm submit)
                    {
                        Submissions++;
                        var response = (SubmitSmResp)submit.CreateDefaultResponse();
                        response.MessageID = "loopback-response";
                        await WriteAsync(response);
                    }
                    else if (pdu.Header.CommandType == CommandType.EnquireLink)
                        await WriteAsync(((RequestPDU)pdu).CreateDefaultResponse());
                    else if (_pending.TryRemove(pdu.Header.SequenceNumber, out var waiter))
                        waiter.TrySetResult(pdu);
                }
            }
            catch (Exception) when (_stop.IsCancellationRequested)
            {
            }
            catch (Exception exception) when (exception is IOException or EndOfStreamException)
            {
                _ended.TrySetResult();
            }
        }

        private async Task<PDU> ReadAsync(CancellationToken cancellationToken)
        {
            var headerBytes = await ReadExactlyAsync(16, cancellationToken);
            var header = PDUHeader.Parse(new ByteBuffer(headerBytes), _encoding);
            var pdu = PDU.CreatePDU(header, _encoding);
            var bodyLength = (int)header.CommandLength - 16;
            if (bodyLength > 0)
                pdu.SetBodyData(new ByteBuffer(await ReadExactlyAsync(bodyLength, cancellationToken)));
            return pdu;
        }

        private async Task<byte[]> ReadExactlyAsync(int count, CancellationToken cancellationToken)
        {
            var buffer = new byte[count];
            await _stream!.ReadExactlyAsync(buffer, cancellationToken);
            return buffer;
        }

        private async Task WriteAsync(PDU pdu)
        {
            // Tests push messages concurrently; a stream takes one write at a time.
            await _writeLock.WaitAsync(_stop.Token);
            try { await _stream!.WriteAsync(pdu.GetBytes(), _stop.Token); }
            finally { _writeLock.Release(); }
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            _connection?.Dispose();
            _listener.Stop();
            if (_reader is not null)
                await _reader;
        }
    }

    private sealed record CapturedLog(LogLevel Level, string Category, string Message);

    private sealed class CapturingLoggerFactory : ILoggerFactory
    {
        public ConcurrentQueue<CapturedLog> Entries { get; } = new();

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(categoryName, Entries);

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }

        private sealed class CapturingLogger(string category, ConcurrentQueue<CapturedLog> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) =>
                entries.Enqueue(new CapturedLog(logLevel, category, formatter(state, exception)));
        }
    }
}
