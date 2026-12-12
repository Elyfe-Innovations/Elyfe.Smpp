using JamaaTech.Smpp.Net.Lib;
using JamaaTech.Smpp.Net.Lib.Protocol;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using FakeSmsc = Elyfe.Smpp.Client.Tests.DeliverSmClassificationTests.FakeSmsc;

namespace Elyfe.Smpp.Client.Tests;

public class SmscClientTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private static SmscClient CreateClient(FakeSmsc peer) =>
        new(NullLogger<SmscClient>.Instance, Options.Create(new SmscOptions
        {
            Host = "127.0.0.1",
            Port = peer.Port,
            SystemId = "test",
            Password = "test",
            Reconnect = false
        }));

    private static Task ConnectAsync(FakeSmsc peer, SmscClient client) =>
        Task.WhenAll(peer.AcceptBindAsync(), Task.Run(() => client.ConnectAsync())).WaitAsync(Timeout);

    [Fact]
    public async Task InitialState_ShouldBeClosed()
    {
        await using var peer = new FakeSmsc();
        using var client = CreateClient(peer);
        Assert.Equal(SmppConnectionState.Closed, client.ConnectionState);
    }

    [Fact]
    public async Task ConnectAsync_WhenClosed_ShouldTransitionToBound()
    {
        await using var peer = new FakeSmsc();
        using var client = CreateClient(peer);
        var states = new List<SmppConnectionState>();
        client.ConnectionStateChanged += (_, e) => states.Add(e.NewState);

        await ConnectAsync(peer, client);

        Assert.Equal(SmppConnectionState.Bound, client.ConnectionState);
        Assert.Equal(new[] { SmppConnectionState.Connecting, SmppConnectionState.Bound }, states);
    }

    [Fact]
    public async Task DisconnectAsync_WhenBound_ShouldTransitionToClosed()
    {
        await using var peer = new FakeSmsc();
        using var client = CreateClient(peer);
        await ConnectAsync(peer, client);

        var states = new List<SmppConnectionState>();
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.ConnectionStateChanged += (_, e) =>
        {
            states.Add(e.NewState);
            if (e.NewState == SmppConnectionState.Closed) closed.TrySetResult();
        };

        await client.DisconnectAsync();
        await Task.WhenAll(closed.Task, peer.Ended).WaitAsync(Timeout);

        Assert.Equal(SmppConnectionState.Closed, client.ConnectionState);
        Assert.Equal(new[] { SmppConnectionState.Unbinding, SmppConnectionState.Closed }, states);
    }

    [Theory]
    [InlineData(SmppConnectionState.Connecting)]
    [InlineData(SmppConnectionState.Bound)]
    [InlineData(SmppConnectionState.Unbinding)]
    [InlineData(SmppConnectionState.Closed)]
    public async Task A_failing_state_observer_cannot_strand_a_bind_or_disconnect(SmppConnectionState failingState)
    {
        await using var peer = new FakeSmsc();
        using var client = CreateClient(peer);
        var observed = new List<SmppConnectionState>();
        client.ConnectionStateChanged += (_, e) =>
        {
            if (e.NewState == failingState) throw new InvalidOperationException("observer failed");
        };
        client.ConnectionStateChanged += (_, e) => observed.Add(e.NewState);

        await ConnectAsync(peer, client);
        await client.DisconnectAsync();
        await peer.Ended.WaitAsync(Timeout);

        Assert.Equal(SmppConnectionState.Closed, client.ConnectionState);
        Assert.Equal(new[] { SmppConnectionState.Connecting, SmppConnectionState.Bound,
            SmppConnectionState.Unbinding, SmppConnectionState.Closed }, observed);
    }

    [Fact]
    public async Task A_state_observer_can_wait_for_a_disconnect_on_another_thread()
    {
        await using var peer = new FakeSmsc();
        using var client = CreateClient(peer);
        using var resume = new ManualResetEventSlim();
        var bound = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observed = new System.Collections.Concurrent.ConcurrentQueue<SmppConnectionState>();
        client.ConnectionStateChanged += (_, e) =>
        {
            observed.Enqueue(e.NewState);
            if (e.NewState != SmppConnectionState.Bound) return;
            bound.TrySetResult();
            resume.Wait(Timeout + Timeout);
        };

        var connect = Task.WhenAll(peer.AcceptBindAsync(), Task.Run(() => client.ConnectAsync()));
        await bound.Task.WaitAsync(Timeout);
        var disconnect = Task.Run(() => client.DisconnectAsync());
        try { await disconnect.WaitAsync(Timeout); }
        finally
        {
            resume.Set();
            await Task.WhenAll(connect, disconnect).WaitAsync(Timeout);
        }

        await peer.Ended.WaitAsync(Timeout);
        Assert.Equal(SmppConnectionState.Closed, client.ConnectionState);
        Assert.Equal(new[] { SmppConnectionState.Connecting, SmppConnectionState.Bound,
            SmppConnectionState.Unbinding, SmppConnectionState.Closed }, observed);
    }

    [Fact]
    public async Task Disconnect_while_binding_cannot_publish_a_late_session()
    {
        await using var peer = new FakeSmsc();
        using var client = CreateClient(peer);
        var states = new System.Collections.Concurrent.ConcurrentQueue<SmppConnectionState>();
        client.ConnectionStateChanged += (_, e) => states.Enqueue(e.NewState);
        var pending = Task.Run(() => client.ConnectAsync());
        var request = await peer.AcceptBindRequestAsync().WaitAsync(Timeout);
        await client.DisconnectAsync();
        await peer.RespondToBindAsync(request);

        await pending.WaitAsync(Timeout);
        Assert.Equal(SmppConnectionState.Closed, client.ConnectionState);
        Assert.DoesNotContain(SmppConnectionState.Bound, states);
        Assert.True(await peer.SessionEndsAsync(Timeout));
    }

    [Fact]
    public async Task SendSmsAsync_WhenNotBound_ShouldThrowInvalidOperationException()
    {
        await using var peer = new FakeSmsc();
        using var client = CreateClient(peer);
        var pdu = new SubmitSm(new SmppEncodingService());
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.SendSingleSmsAsync(pdu));
    }

    [Fact]
    public async Task SendSmsAsync_WhenBound_ShouldCallSessionSendPdu()
    {
        await using var peer = new FakeSmsc();
        using var client = CreateClient(peer);
        await ConnectAsync(peer, client);
        var pdu = new SubmitSm(new SmppEncodingService());
        pdu.SourceAddress.Address = "1000";
        pdu.DestinationAddress.Address = "2000";
        pdu.SetMessageText("test", DataCoding.ASCII);

        var response = await client.SendSingleSmsAsync(pdu).WaitAsync(Timeout);

        Assert.Equal(1, peer.Submissions);
        Assert.Equal("loopback-response", response.MessageID);
        Assert.Equal(pdu.Header.SequenceNumber, response.Header.SequenceNumber);
    }

    [Fact]
    public async Task OnPduReceived_WithDeliverSm_ShouldRaiseDeliverSmReceivedEvent()
    {
        await using var peer = new FakeSmsc();
        using var client = CreateClient(peer);
        await ConnectAsync(peer, client);

        var received = new TaskCompletionSource<DeliverSmEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.DeliverSmReceived += (_, e) => received.TrySetResult(e);
        var response = await peer.PushAsync(CommandType.DeliverSm, EsmClass.Default, "test-message");
        var args = await received.Task.WaitAsync(Timeout);

        Assert.Equal("test-message", args.Pdu.GetMessageText());
        Assert.Equal(response.Header.SequenceNumber, args.Pdu.Header.SequenceNumber);
    }
}
