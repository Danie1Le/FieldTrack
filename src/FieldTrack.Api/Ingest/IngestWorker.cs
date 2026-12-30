using System.Buffers;
using System.Diagnostics;
using System.Threading.Channels;
using FieldTrack.Api.Live;
using FieldTrack.Api.Messaging;
using FieldTrack.Domain.Telemetry;
using FieldTrack.Infrastructure.Ingest;
using FieldTrack.Infrastructure.Messaging;
using Microsoft.Extensions.Options;
using MQTTnet;
using MQTTnet.Exceptions;
using MQTTnet.Protocol;
using Npgsql;

namespace FieldTrack.Api.Ingest;

/// <summary>
/// Subscribes to Device telemetry and stores each Reading exactly once (ADR 0004): messages are batched,
/// each batch is written in one transaction, and PUBACKs go out only after it commits, in receive order.
/// A crash before that leaves the messages unacknowledged in the broker session, which redelivers them
/// on the next connect; the Reading key table drops any copy already stored (ADR 0003). A message that cannot
/// become a Reading is acknowledged the same way, stored as a Rejected message in its batch's transaction, and a
/// redelivered copy of one already stored is dropped too. After the PUBACKs, a separate push loop sends the
/// committed changes to the dashboards through <see cref="LivePush"/>, best effort: Alerts at once, changed Assets at
/// most every <see cref="PushAssetsEvery"/> (ADR 0005). Every <see cref="SweepEvery"/>, between batches on the same
/// loop, it sweeps for silent Devices: Offline Alerts and Assets turning Offline (ADR 0005). The worker is a
/// single instance (spec #21).
/// </summary>
public sealed partial class IngestWorker(
    IOptions<BrokerOptions> broker,
    IOptions<IngestOptions> options,
    NpgsqlDataSource dataSource,
    TimeProvider time,
    IngestMetrics metrics,
    LivePush live,
    ILogger<IngestWorker> logger,
    IIngestCrashPoints? crashes = null) : BackgroundService
{
    /// <summary>
    /// Every Device's telemetry topic, <c>fieldtrack/{version}/devices/{serialNumber}/telemetry</c>, in every
    /// version, so a message on a version other than <see cref="ContractVersion"/> is rejected instead of left unread.
    /// </summary>
    public const string TopicFilter = "fieldtrack/+/devices/+/telemetry";

    /// <summary>The one version of the telemetry contract ingest reads (spec #21).</summary>
    public const string ContractVersion = "v1";

    /// <summary>The source of the trace spans ingest starts.</summary>
    public const string ActivitySourceName = "FieldTrack.Ingest";

    /// <summary>
    /// The topic each ingest session publishes its caught-up marker on and subscribes to (ADR 0005 restart grace). The
    /// payload is the session's own random token, so a marker an earlier session left unacknowledged is ignored.
    /// </summary>
    public const string CaughtUpTopic = "fieldtrack/ingest/caught-up";

    /// <summary>How long the broker keeps the session, and its queued messages, while the worker is away.</summary>
    public const uint SessionExpirySeconds = 3_600;

    /// <summary>A batch closes at this many messages...</summary>
    public const int BatchSize = 1_000;

    /// <summary>...or this long after its first message (ADR 0004: p95 publish-to-commit under 200 ms).</summary>
    public static readonly TimeSpan FlushAfter = TimeSpan.FromMilliseconds(25);

    /// <summary>
    /// The TCP send and receive buffer of the broker connection: room for every message the broker may have in flight
    /// (ReceiveMaximum, 2,000 Readings of a few hundred bytes), so the TCP window never throttles a backlog (#116).
    /// MQTTnet's default is 8 KB; on Linux that window holds ~40 Readings, and a backlog drains one window per ~200 ms
    /// TCP stall. Linux caps the buffer at <c>net.core.rmem_max</c>.
    /// </summary>
    public const int SocketBufferSize = 1 << 20;

    /// <summary>How often the worker sweeps for silent Devices, so an Offline Alert is at most this late (ADR 0005).</summary>
    public static readonly TimeSpan SweepEvery = TimeSpan.FromSeconds(1);

    private static readonly TimeSpan _retryAfter = TimeSpan.FromSeconds(2);

    // Filters earlier versions subscribed to. A resumed session keeps them beside TopicFilter, and a message
    // matching both would be delivered, and so rejected, twice.
    private static readonly string[] _retiredTopicFilters = ["fieldtrack/v1/devices/+/telemetry"];

    private static readonly ActivitySource _activities = new(ActivitySourceName);

    // The last sweep's time, kept across ingest sessions, so an Asset that turns Offline while a session restarts is
    // still pushed by the next sweep (ADR 0005).
    private DateTimeOffset _lastSweep;

    /// <summary>How long changed Assets are collected before one push carries them all; Alerts never wait for it (ADR 0005).</summary>
    public static readonly TimeSpan PushAssetsEvery = TimeSpan.FromMilliseconds(250);

    // How long pushes may still run once ingest has stopped, so a stuck dashboard cannot use up its shutdown time.
    private static readonly TimeSpan _lastPushWithin = TimeSpan.FromSeconds(2);

    /// <summary>How many committed batches may wait for the push loop before the oldest is dropped.</summary>
    public const int PushBacklog = 64;

    // #35: ingest never waits on a push. Batches queue here for the push loop; when it falls behind (a slow dashboard,
    // a slow database), the oldest batch's changes are dropped, which ADR 0005 allows: dashboards catch up on reload.
    private readonly Channel<WrittenBatch> _committed = Channel.CreateBounded<WrittenBatch>(
        new BoundedChannelOptions(PushBacklog) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true, SingleWriter = true },
        _ => LogPushDropped(logger));

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var giveUp = new CancellationTokenSource();
        var pushing = PushAsync(giveUp.Token);
        try
        {
            await IngestAsync(stoppingToken);
        }
        finally
        {
            // Nothing commits any more: the push loop sends what it still holds and ends.
            _committed.Writer.Complete();
            giveUp.CancelAfter(_lastPushWithin);
            await pushing;
        }
    }

    private async Task IngestAsync(CancellationToken stoppingToken)
    {
        _lastSweep = time.GetUtcNow();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunSessionAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                // MQTT has no negative acknowledgement: the broker resends unacknowledged messages only on
                // reconnect, so every failure ends the session and starts a new one.
                LogSessionFailed(exception, _retryAfter);
                try
                {
                    await Task.Delay(_retryAfter, time, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    private async Task RunSessionAsync(CancellationToken stoppingToken)
    {
        // The MQTT client calls the handler for one message at a time, so channel order is receive order.
        // ReceiveMaximum bounds only QoS 1 messages; a full channel makes the handler wait, which stalls the
        // client's receive loop and so pushes back on a QoS 0 flood instead of growing memory. The capacity
        // holds every QoS 1 message the broker may have in flight, so those never wait.
        var received = Channel.CreateBounded<ReceivedMessage>(new BoundedChannelOptions(2 * BatchSize)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = true,
        });
        using var client = new MqttClientFactory().CreateMqttClient();
        client.ApplicationMessageReceivedAsync += async args =>
        {
            args.AutoAcknowledge = false;
            try
            {
                await received.Writer.WriteAsync(new ReceivedMessage(args, time.GetUtcNow()));
            }
            catch (ChannelClosedException)
            {
                // The session is ending; the unacknowledged message is redelivered on the next connect.
            }
        };
        client.DisconnectedAsync += args =>
        {
            received.Writer.TryComplete(new MqttCommunicationException($"Disconnected from the broker: {args.Reason}."));
            return Task.CompletedTask;
        };

        await using var writer = await ReadingWriter.OpenAsync(dataSource, time, stoppingToken, crashes);
        var connected = await client.ConnectAsync(ClientOptions(), stoppingToken);
        // MQTTnet returns a refused CONNACK (bad credentials, say) instead of throwing.
        if (connected.ResultCode != MqttClientConnectResultCode.Success)
        {
            throw new MqttCommunicationException($"The broker refused the connection: {connected.ResultCode}.");
        }

        // Subscribing again is harmless on a resumed session and restores the subscription if it expired.
        await client.SubscribeAsync(
            new MqttClientSubscribeOptionsBuilder()
                .WithTopicFilter(TopicFilter, MqttQualityOfServiceLevel.AtLeastOnce)
                .WithTopicFilter(CaughtUpTopic, MqttQualityOfServiceLevel.AtLeastOnce)
                .Build(),
            stoppingToken);
        // Harmless when the session never had them: the broker answers NoSubscriptionExisted.
        foreach (var retired in _retiredTopicFilters)
        {
            await client.UnsubscribeAsync(retired, stoppingToken);
        }

        // ADR 0005 restart grace: Readings still queued in the broker would end a Device's silence, so Offline rules
        // raise nothing until this session has received its backlog, and count from then. Mosquitto keeps one queue per
        // session across topics, so this marker comes back behind every message it already held for the session, and
        // those are stored with or before the marker's batch.
        var marker = Guid.NewGuid().ToByteArray();
        await client.PublishAsync(
            new MqttApplicationMessageBuilder()
                .WithTopic(CaughtUpTopic).WithPayload(marker).WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce).Build(),
            stoppingToken);

        LogConnected(options.Value.ClientId, connected.IsSessionPresent);

        DateTimeOffset? caughtUpAt = null;
        var nextSweep = time.GetUtcNow() + SweepEvery;
        try
        {
            while (true)
            {
                var batch = await NextBatchAsync(received.Reader, nextSweep - time.GetUtcNow(), stoppingToken);
                if (await StoreAsync(writer, batch, marker, stoppingToken))
                {
                    caughtUpAt ??= time.GetUtcNow();
                }

                var now = time.GetUtcNow();
                if (now < nextSweep)
                {
                    continue;
                }

                // Everything received up to the sweep time is stored first, so the sweep never finds a Device silent
                // whose Reading is already waiting here.
                while (ReceivedUpTo(received.Reader, now) is { Count: > 0 } waiting)
                {
                    if (await StoreAsync(writer, waiting, marker, stoppingToken))
                    {
                        caughtUpAt ??= time.GetUtcNow();
                    }
                }

                var swept = await writer.SweepAsync(_lastSweep, now, caughtUpAt, stoppingToken);
                metrics.RecordSweep(swept);
                Enqueue(swept);
                _lastSweep = now;
                // Fixed rate from the due time, so the 1 s bound holds under load; a sweep that fell a whole interval
                // behind skips ahead instead of bursting.
                nextSweep += SweepEvery;
                if (nextSweep <= now)
                {
                    nextSweep = now + SweepEvery;
                }
            }
        }
        finally
        {
            // Release a handler waiting on a full channel, so the client can disconnect.
            received.Writer.TryComplete();
            if (client.IsConnected)
            {
                await client.DisconnectAsync(cancellationToken: CancellationToken.None);
            }
        }
    }

    // Stores a batch and acknowledges it; returns whether it held this session's caught-up marker.
    private async Task<bool> StoreAsync(ReadingWriter writer, List<ReceivedMessage> batch, byte[] marker, CancellationToken stoppingToken)
    {
        if (batch.Count == 0)
        {
            return false;
        }

        // Caught-up markers are not telemetry: they are acknowledged with the batch but never stored or counted.
        var telemetry = batch.Where(message => message.Args.ApplicationMessage.Topic != CaughtUpTopic).ToList();
        var caughtUp = batch.Any(message => message.Args.ApplicationMessage.Topic == CaughtUpTopic
                                            && message.Args.ApplicationMessage.Payload.ToArray().AsSpan().SequenceEqual(marker));
        if (telemetry.Count == 0)
        {
            foreach (var message in batch)
            {
                await message.Args.AcknowledgeAsync(CancellationToken.None);
            }

            return caughtUp;
        }

        // The span runs to the end of the batch, acknowledgements and push enqueue included, not the wait for its first
        // message; Npgsql's spans nest in it.
        using var activity = _activities.StartActivity("ingest batch");
        var (readings, rejected) = Parse(telemetry);
        var started = Stopwatch.GetTimestamp();
        WrittenBatch written;
        try
        {
            written = await writer.WriteAsync(readings, rejected, stoppingToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Otherwise a failed batch looks like a successful one in the trace.
            activity?.AddException(exception);
            activity?.SetStatus(ActivityStatusCode.Error);
            throw;
        }

        activity?.SetTag("fieldtrack.ingest.batch_size", telemetry.Count);
        metrics.RecordBatch([.. telemetry.Select(message => message.ReceivedTime)], time.GetUtcNow(), Stopwatch.GetElapsedTime(started), written);
        crashes?.Reached(IngestCrashPoint.AfterCommit);

        // Committed: from here a crash only causes redelivery of what is stored, which the Reading key
        // table and the redelivered Rejected message check drop, so finish acknowledging even while stopping.
        foreach (var message in batch)
        {
            await message.Args.AcknowledgeAsync(CancellationToken.None);
        }

        // Pushed only now, after commit (ADR 0005) and after the PUBACKs (#35), so neither waits on it.
        Enqueue(written);
        return caughtUp;
    }

    // Hands a committed batch or sweep to the push loop, unless it changed nothing the dashboards show.
    private void Enqueue(WrittenBatch written)
    {
        if (written.AssetIds.Count > 0 || written.RaisedAlertIds.Count > 0 || written.ResolvedAlertIds.Count > 0)
        {
            _committed.Writer.TryWrite(written);
        }
    }

    /// <summary>
    /// The push loop: sends the changes of committed batches to the dashboards, one push at a time, so a slow push costs
    /// pushes, never ingest. Alerts go at once, with their Assets. Other changed Assets wait until
    /// <see cref="PushAssetsEvery"/> after the first of them, or until ingest ends. Only their ids are kept: each push
    /// reads the Assets as they are then, so a late one never carries an older state than one before it.
    /// <see cref="LivePush"/> logs its own failures.
    /// </summary>
    private async Task PushAsync(CancellationToken giveUp)
    {
        HashSet<Guid> assetIds = [];
        Task? assetsDue = null;
        try
        {
            var ingesting = true;
            var committed = _committed.Reader.WaitToReadAsync(giveUp).AsTask();
            while (ingesting)
            {
                await Task.WhenAny(committed, assetsDue ?? committed);
                HashSet<Guid> raisedAlertIds = [], resolvedAlertIds = [];
                if (committed.IsCompleted)
                {
                    ingesting = await committed;
                    while (_committed.Reader.TryRead(out var written))
                    {
                        assetIds.UnionWith(written.AssetIds);
                        raisedAlertIds.UnionWith(written.RaisedAlertIds);
                        resolvedAlertIds.UnionWith(written.ResolvedAlertIds);
                    }

                    committed = _committed.Reader.WaitToReadAsync(giveUp).AsTask();
                }

                if (assetIds.Count > 0)
                {
                    assetsDue ??= Task.Delay(PushAssetsEvery, time, giveUp);
                }

                var pushAssets = !ingesting || assetsDue is { IsCompleted: true };
                await live.PushAsync(pushAssets ? assetIds : [], raisedAlertIds, resolvedAlertIds, giveUp);
                if (pushAssets)
                {
                    assetIds.Clear();
                    assetsDue = null;
                }
            }
        }
        catch (OperationCanceledException) when (giveUp.IsCancellationRequested)
        {
        }
    }

    /// <summary>The MQTT options the worker connects with; internal so a test can check the socket buffers (#116).</summary>
    internal MqttClientOptions ClientOptions()
    {
        var builder = new MqttClientOptionsBuilder()
            .WithBroker(broker.Value)
            .WithClientId(options.Value.ClientId)
            .WithCleanStart(false)
            .WithSessionExpiryInterval(SessionExpirySeconds)
            // The broker sends at most this many unacknowledged messages, so a full batch never waits on its own acks.
            .WithReceiveMaximum(2 * BatchSize);
        // Only MQTTnet's TCP channel pins the socket buffers small. Over WebSockets .NET opens the socket with the OS defaults,
        // which Linux auto-tunes, so there is nothing to raise.
        if (broker.Value.Transport == BrokerTransport.Tcp)
        {
            builder.WithTcpServer(tcp => tcp.BufferSize = SocketBufferSize);
        }

        return builder.Build();
    }

    /// <summary>
    /// The next batch, or an empty one once <paramref name="sweepIn"/> passes with no message, so the loop can sweep.
    /// When a sweep is due it returns at once, and the loop stores only what was received up to the sweep time
    /// (<see cref="ReceivedUpTo"/>) before sweeping, so a busy broker never starves the sweep.
    /// </summary>
    private async Task<List<ReceivedMessage>> NextBatchAsync(ChannelReader<ReceivedMessage> reader, TimeSpan sweepIn, CancellationToken stoppingToken)
    {
        if (sweepIn <= TimeSpan.Zero)
        {
            return [];
        }

        using (var sweepDue = new CancellationTokenSource(sweepIn, time))
        using (var wait = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, sweepDue.Token))
        {
            try
            {
                if (!await reader.WaitToReadAsync(wait.Token))
                {
                    throw new ChannelClosedException();
                }
            }
            catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
            {
                return [];
            }
        }

        var batch = new List<ReceivedMessage>(BatchSize);
        using var flush = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        flush.CancelAfter(FlushAfter);
        while (batch.Count < BatchSize)
        {
            if (reader.TryRead(out var message))
            {
                batch.Add(message);
                continue;
            }

            try
            {
                if (!await reader.WaitToReadAsync(flush.Token))
                {
                    break;
                }
            }
            catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }

        return batch;
    }

    // Up to a batch of the messages already waiting that were received at or before cutoff, without waiting for more.
    private static List<ReceivedMessage> ReceivedUpTo(ChannelReader<ReceivedMessage> reader, DateTimeOffset cutoff)
    {
        var batch = new List<ReceivedMessage>();
        while (batch.Count < BatchSize && reader.TryPeek(out var next) && next.ReceivedTime <= cutoff && reader.TryRead(out next))
        {
            batch.Add(next);
        }

        return batch;
    }

    /// <summary>
    /// Reads each message as a Reading, or as a Rejected message when its topic version or payload breaks the
    /// contract. Whether its Device is known and not Archived is decided when the batch is stored. A message gets
    /// the first reason in this order: topic version, then payload, then Device. So a malformed payload from an
    /// unknown or Archived Device is rejected for its payload: the Device check needs a parsed Reading.
    /// </summary>
    private static (List<ReceivedReading> Readings, List<ReceivedRejectedMessage> Rejected) Parse(List<ReceivedMessage> batch)
    {
        var readings = new List<ReceivedReading>(batch.Count);
        var rejected = new List<ReceivedRejectedMessage>();
        foreach (var (args, receivedTime) in batch)
        {
            var message = args.ApplicationMessage;
            var payload = message.Payload.ToArray();
            void Reject(RejectReason reason) => rejected.Add(new(message.Topic, payload, reason, receivedTime, message.Dup));

            var (version, serialNumber) = TopicLevels(message.Topic);
            if (version != ContractVersion)
            {
                Reject(RejectReason.UnknownTopicVersion);
            }
            else if (TelemetryPayload.TryParse(payload, receivedTime, out var reading, out var reason))
            {
                readings.Add(new ReceivedReading(message.Topic, serialNumber, reading, receivedTime, payload, message.Dup));
            }
            else
            {
                Reject(reason);
            }
        }

        return (readings, rejected);
    }

    /// <summary>The version and serial number levels of a topic that <see cref="TopicFilter"/> matched.</summary>
    private static (string Version, string SerialNumber) TopicLevels(string topic)
    {
        // fieldtrack/{version}/devices/{serialNumber}/telemetry
        var levels = topic.Split('/');
        return (levels[1], levels[3]);
    }

    [LoggerMessage(LogLevel.Information, "Ingest connected as {ClientId}, session resumed: {SessionPresent}.")]
    private partial void LogConnected(string clientId, bool sessionPresent);

    [LoggerMessage(LogLevel.Error, "Ingest session failed; reconnecting in {RetryAfter}.")]
    private partial void LogSessionFailed(Exception exception, TimeSpan retryAfter);

    [LoggerMessage(LogLevel.Warning, "Live push fell behind; dropped a committed batch's changes, dashboards catch up when they reload.")]
    private static partial void LogPushDropped(ILogger logger);

    private sealed record ReceivedMessage(MqttApplicationMessageReceivedEventArgs Args, DateTimeOffset ReceivedTime);
}
