using System.Threading.Channels;
using MQTTnet;
using MQTTnet.Client;
using MQTTnet.Formatter;
using MQTTnet.Packets;
using Smartgn.Telemetry.Configuration;
using Smartgn.Telemetry.Domain;

namespace Smartgn.Telemetry.Infrastructure;

/// <summary>
/// Singleton connection to the MQTT 5 broker (report component
/// "MqttConnectionManager"): one client per process, QoS 1 subscription to
/// <c>smartgn/devices/+/telemetry</c> and reconnects with the documented
/// 1-2-4-8-16-30 s backoff. Inbound messages are only acknowledged after the
/// consumer handled them, so a crash before storage triggers redelivery and
/// deduplication absorbs the duplicate.
/// </summary>
public sealed class MqttConnectionManager : IDisposable
{
    private static readonly TimeSpan[] ReconnectBackoff =
    [
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(4),
        TimeSpan.FromSeconds(8),
        TimeSpan.FromSeconds(16),
        TimeSpan.FromSeconds(30),
    ];

    private readonly MqttSettings _settings;
    private readonly ILogger<MqttConnectionManager> _logger;
    private readonly IMqttClient _client;
    private readonly CancellationTokenSource _stopping = new();
    private TaskCompletionSource _disconnected = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? _runner;
    private const ushort ReceiveMaximum = 128;
    private const int ReceiverWorkers = 32;
    private volatile Channel<MqttApplicationMessageReceivedEventArgs>[]? _received;

    public MqttConnectionManager(MqttSettings settings, ILogger<MqttConnectionManager> logger)
    {
        _settings = settings;
        _logger = logger;

        var factory = new MqttFactory();
        _client = factory.CreateMqttClient();

        _client.ApplicationMessageReceivedAsync += OnMessageReceivedAsync;
        _client.DisconnectedAsync += OnDisconnectedAsync;
    }

    /// <summary>Processes an inbound message before the receiver sends PUBACK.</summary>
    public event Func<string, byte[], CancellationToken, Task>? MessageReceived;

    public bool IsConnected => _client.IsConnected;

    /// <summary>Starts the connect/subscribe/supervise loop in the background.</summary>
    public void Start()
    {
        if (_runner is not null)
        {
            return;
        }

        _runner = Task.Run(() => RunAsync(_stopping.Token));
    }

    public async Task StopAsync()
    {
        _stopping.Cancel();
        if (_runner is not null)
        {
            try
            {
                await _runner;
            }
            catch (OperationCanceledException)
            {
            }
        }

        if (_client.IsConnected)
        {
            try
            {
                await _client.DisconnectAsync();
            }
            catch (Exception exception)
            {
                _logger.LogDebug(exception, "MQTT disconnect raised during shutdown");
            }
        }
    }

    public void Dispose()
    {
        _stopping.Cancel();
        _stopping.Dispose();
        _client.Dispose();
        GC.SuppressFinalize(this);
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        var attempt = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            using var receiveLifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            // Preserve broker delivery order within each device topic while batching across devices.
            var received = Enumerable.Range(0, ReceiverWorkers)
                .Select(_ => Channel.CreateBounded<MqttApplicationMessageReceivedEventArgs>(ReceiveMaximum))
                .ToArray();
            var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _disconnected = disconnected;
            _received = received;
            var workers = received
                .Select(channel => ReceiveAsync(channel.Reader, disconnected, receiveLifetime.Token))
                .ToArray();
            try
            {
                var connected = await _client.ConnectAsync(BuildOptions(), cancellationToken);
                if (!connected.IsSessionPresent)
                {
                    await SubscribeAsync(cancellationToken);
                }
                _logger.LogInformation("Connected to MQTT broker {Url} as {ClientId}", _settings.Url, _settings.ClientId);


                if (_client.IsConnected)
                {
                    await disconnected.Task.WaitAsync(cancellationToken);
                    if (_client.IsConnected)
                    {
                        await _client.DisconnectAsync();
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "MQTT connection cycle failed");
            }
            finally
            {
                _received = null;
                receiveLifetime.Cancel();
                foreach (var channel in received)
                {
                    channel.Writer.TryComplete();
                }
                await Task.WhenAll(workers);
            }

            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            var delay = ReconnectBackoff[Math.Min(attempt, ReconnectBackoff.Length - 1)];
            attempt++;
            _logger.LogInformation("Reconnecting to MQTT broker in {Delay}s", delay.TotalSeconds);
            try
            {
                await Task.Delay(delay, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task SubscribeAsync(CancellationToken cancellationToken)
    {
        var options = new MqttClientSubscribeOptionsBuilder()
            .WithTopicFilter(filter => filter.WithTopic(_settings.Topic).WithAtLeastOnceQoS())
            .Build();
        var result = await _client.SubscribeAsync(options, cancellationToken);
        if (result.Items.Count != 1 || (int)result.Items.Single().ResultCode != 1)
        {
            // A failed subscription must leave no resumable empty session.
            await _client.DisconnectAsync(new MqttClientDisconnectOptions { SessionExpiryInterval = 0 }, cancellationToken);
            throw new InvalidOperationException("EMQX did not grant the required QoS 1 telemetry subscription.");
        }
    }

    private MqttClientOptions BuildOptions()
    {
        var builder = new MqttClientOptionsBuilder()
            .WithClientId(_settings.ClientId)
            .WithProtocolVersion(MqttProtocolVersion.V500)
            .WithCleanSession(false)
            .WithSessionExpiryInterval(_settings.SessionExpirySeconds)
            .WithReceiveMaximum(ReceiveMaximum);

        var uri = new Uri(_settings.Url);
        var useTls = uri.Scheme is "ssl" or "tls" or "mqtts";
        var port = uri.Port > 0 ? uri.Port : (useTls ? 8883 : 1883);
        builder = builder.WithTcpServer(uri.Host, port);

        if (!string.IsNullOrEmpty(_settings.Username))
        {
            builder = builder.WithCredentials(_settings.Username, _settings.Password ?? string.Empty);
        }

        if (useTls)
        {
            builder = builder.WithTlsOptions(new MqttClientTlsOptions
            {
                UseTls = true,
            });
        }

        return builder.Build();
    }

    private Task OnMessageReceivedAsync(MqttApplicationMessageReceivedEventArgs args)
    {
        args.AutoAcknowledge = false;
        var receivers = _received;
        var partition = (uint)StringComparer.Ordinal.GetHashCode(args.ApplicationMessage.Topic) % ReceiverWorkers;
        if (receivers != null && !receivers[partition].Writer.TryWrite(args))
        {
            _disconnected.TrySetResult();
        }
        return Task.CompletedTask;
    }

    private async Task ReceiveAsync(ChannelReader<MqttApplicationMessageReceivedEventArgs> reader,
        TaskCompletionSource disconnected, CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var args in reader.ReadAllAsync(cancellationToken))
            {
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var handler = MessageReceived ?? throw new InvalidOperationException("MQTT consumer is unavailable.");
                    await handler(args.ApplicationMessage.Topic, args.ApplicationMessage.PayloadSegment.ToArray(), cancellationToken);
                    await args.AcknowledgeAsync(cancellationToken);
                }
                catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
                {
                    _logger.LogWarning(exception,
                        "Telemetry processing interrupted on {Topic}; reconnecting without PUBACK",
                        args.ApplicationMessage.Topic);
                    disconnected.TrySetResult();
                    return;
                }
            }
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            // Unacknowledged packets remain in the broker session for replay.
        }
    }

    private Task OnDisconnectedAsync(MqttClientDisconnectedEventArgs args)
    {
        _logger.LogWarning("MQTT connection lost: {Reason}", args.ClientWasConnected ? args.Reason.ToString() : "not_connected");
        _disconnected.TrySetResult();
        return Task.CompletedTask;
    }
}
