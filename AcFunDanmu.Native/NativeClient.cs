using System.Text.Json;
using AcFunDanmu;

namespace AcFunDanmu.Native;

/// <summary>
/// One native client: owns the login, the monitors and the event queue.
/// </summary>
/// <remarks>
/// Producers run on .NET threads and enqueue under one lock. <see cref="NextEvent"/> takes the same lock, so
/// concurrent native readers each receive one event and never block a producer for longer than an enqueue.
/// </remarks>
internal sealed class NativeClient : IDisposable
{
    private readonly NativeConfig _config;
    private readonly object _gate = new();
    private readonly Queue<byte[]> _critical = new();
    private readonly Queue<byte[]> _danmaku = new();
    private readonly CancellationTokenSource _life = new();
    private readonly ManualResetEventSlim _readersDone = new(true);

    private bool _stopped;
    private int _state;
    private long _seq;
    private int _readers;

    private Client? _live;
    private ImClient? _im;
    private NotifyClient? _notify;
    private BadgePoller? _poller;
    private Task? _run;
    private Task? _imRun;
    private Task? _pollerRun;
    private Task? _liveRun;

    public NativeClient(NativeConfig config) => _config = config;

    /// <summary>Starts the login and the monitors in the background; returns immediately.</summary>
    public int Start()
    {
        lock (_gate)
        {
            if (_state != 0) return -1;
            _state = 1;
        }

        _run = Task.Run(RunAsync);
        return 0;
    }

    /// <summary>Blocks up to <paramref name="timeoutMs"/> for the next event; null means timeout or stopped.</summary>
    public byte[]? NextEvent(int timeoutMs)
    {
        Interlocked.Increment(ref _readers);
        _readersDone.Reset();

        try
        {
            var deadline = timeoutMs < 0 ? long.MaxValue : Environment.TickCount64 + timeoutMs;

            lock (_gate)
            {
                while (true)
                {
                    if (_critical.Count > 0) return _critical.Dequeue();
                    if (_danmaku.Count > 0) return _danmaku.Dequeue();
                    if (_stopped) return null;
                    if (timeoutMs == 0) return null;

                    var remaining = deadline == long.MaxValue
                        ? Timeout.Infinite
                        : (int)Math.Min(int.MaxValue, Math.Max(1, deadline - Environment.TickCount64));

                    if (!Monitor.Wait(_gate, remaining)) return null;
                }
            }
        }
        finally
        {
            if (Interlocked.Decrement(ref _readers) == 0) _readersDone.Set();
        }
    }

    /// <summary>Runs one notification pass now.</summary>
    public int PollNotifications()
    {
        var poller = _poller;
        if (poller is null) return -1;

        _ = Task.Run(async () =>
        {
            try
            {
                await poller.PollOnceAsync(_life.Token).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                PublishError($"notification poll: {error.Message}");
            }
        });

        return 0;
    }

    /// <summary>Stops the monitors and wakes any blocked reader.</summary>
    public void Stop()
    {
        lock (_gate)
        {
            if (_state == 2) return;
            _state = 2;
            _stopped = true;
            Monitor.PulseAll(_gate);
        }

        _life.Cancel();
        Wait(_run);
        Wait(_imRun);
        Wait(_pollerRun);
        Wait(_liveRun);
    }

    private async Task RunAsync()
    {
        try
        {
            var live = new Client();
            _live = live;

            var identity = await live.TryRestoreLoginAsync(_life.Token).ConfigureAwait(false);

            if (identity is null)
            {
                PublishError("no saved login; run AcFunDanmuConsole --qr first");
                return;
            }

            if (_config.PrivateMessages)
            {
                var im = new ImClient(identity) { BackfillOnConnect = false };
                _im = im;

                im.MessageReceived += (_, message) => PublishCritical(ImEvent(message));
                im.StatusChanged += (_, status) => PublishCritical(StatusEvent(status));

                _imRun = Task.Run(async () =>
                {
                    try
                    {
                        await im.RunAsync(_life.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        // Stop() cancelled the monitor.
                    }
                    catch (Exception error)
                    {
                        PublishError($"private messages: {error.Message}");
                    }
                });
            }

            if (_config.Notifications)
            {
                var notify = new NotifyClient(identity);
                _notify = notify;

                var poller = new BadgePoller(notify, new BadgeStateStore(),
                    TimeSpan.FromSeconds(_config.PollSeconds));
                _poller = poller;

                poller.Changed += batch => PublishCritical(NotifyEvent(batch));
                poller.Failed += (_, error) => PublishError($"notifications: {error.Message}");

                _pollerRun = Task.Run(async () =>
                {
                    try
                    {
                        await poller.StartAsync(_life.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        // Stop() cancelled the poller.
                    }
                    catch (Exception error)
                    {
                        PublishError($"notifications: {error.Message}");
                    }
                });
            }

            if (_config.RoomId > 0)
            {
                live.Handler += (_, messageType, payload) =>
                    PublishDanmaku(DanmakuEvent(messageType, payload.ToByteArray()));
                live.OnEnd += () => PublishCritical(StatusEvent("LiveEnded"));

                _liveRun = Task.Run(async () =>
                {
                    try
                    {
                        await live.StartAsync(_config.RoomId, _life.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        // Stop() cancelled the live client.
                    }
                    catch (Exception error)
                    {
                        PublishError($"live: {error.Message}");
                    }
                });
            }
        }
        catch (OperationCanceledException)
        {
            // Stop() cancelled the login.
        }
        catch (Exception error)
        {
            PublishError(error.Message);
        }
    }

    private void PublishCritical(byte[] json) => Publish(json, critical: true);

    private void PublishDanmaku(byte[] json) => Publish(json, critical: false);

    private void Publish(byte[] json, bool critical)
    {
        lock (_gate)
        {
            if (_stopped) return;

            var queue = critical ? _critical : _danmaku;
            queue.Enqueue(json);

            if (!critical)
            {
                while (queue.Count > _config.QueueCapacity) queue.Dequeue();
            }

            Monitor.PulseAll(_gate);
        }
    }

    private void PublishError(string message)
    {
        PublishCritical(Build(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("type", "error");
            writer.WriteNumber("seq", NextSeq());
            writer.WriteNumber("ts", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            writer.WriteString("message", message);
            writer.WriteEndObject();
        }));
    }

    private long NextSeq() => Interlocked.Increment(ref _seq);

    private static readonly JsonWriterOptions WriterOptions = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static byte[] Build(Action<Utf8JsonWriter> write)
    {
        using var stream = new MemoryStream();

        using (var writer = new Utf8JsonWriter(stream, WriterOptions))
        {
            write(writer);
        }

        return stream.ToArray();
    }

    private byte[] StatusEvent(ImStatus status) =>
        StatusEvent(status.State.ToString(), status.Detail, status.ErrorCode);

    private byte[] StatusEvent(string state, string? detail = null, int errorCode = 0) => Build(writer =>
    {
        writer.WriteStartObject();
        writer.WriteString("type", "status");
        writer.WriteNumber("seq", NextSeq());
        writer.WriteNumber("ts", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        writer.WriteString("state", state);
        writer.WriteString("detail", detail);
        writer.WriteNumber("errorCode", errorCode);
        writer.WriteEndObject();
    });

    private byte[] DanmakuEvent(string messageType, byte[] payload) => Build(writer =>
    {
        writer.WriteStartObject();
        writer.WriteString("type", "danmaku");
        writer.WriteNumber("seq", NextSeq());
        writer.WriteNumber("ts", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        writer.WriteString("messageType", messageType);
        writer.WriteString("payload", Convert.ToBase64String(payload));
        writer.WriteEndObject();
    });

    private byte[] ImEvent(ImMessage message) => Build(writer =>
    {
        writer.WriteStartObject();
        writer.WriteString("type", "im");
        writer.WriteNumber("seq", NextSeq());
        writer.WriteNumber("ts", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        writer.WriteNumber("seqId", message.SeqId);
        writer.WriteNumber("from", message.FromUid);
        writer.WriteNumber("to", message.ToUid);
        writer.WriteNumber("timestampMs", message.TimestampMs);
        writer.WriteString("contentType", message.ContentType?.ToString());
        writer.WriteNumber("rawContentType", message.RawContentType);
        writer.WriteString("title", message.Title);
        writer.WriteString("content", Convert.ToBase64String(message.Content.ToByteArray()));
        writer.WriteEndObject();
    });

    private byte[] NotifyEvent(NotifyBatch batch) => Build(writer =>
    {
        writer.WriteStartObject();
        writer.WriteString("type", "notify");
        writer.WriteNumber("seq", NextSeq());
        writer.WriteNumber("ts", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        writer.WriteString("category", batch.Category.ToString());
        writer.WriteNumber("total", batch.TotalCount);
        writer.WriteStartArray("items");

        foreach (var item in batch.Items)
        {
            writer.WriteStartObject();
            writer.WriteNumber("id", item.NotifyId);
            writer.WriteNumber("type", item.NotifyType);
            writer.WriteNumber("time", item.Timestamp);
            writer.WriteNumber("user", item.UserId);
            writer.WriteString("name", item.UserName);
            writer.WriteNumber("resource", item.ResourceId);
            writer.WriteNumber("resourceType", item.ResourceType);
            writer.WriteString("text", item.Text);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    });

    private static void Wait(Task? task)
    {
        if (task is null) return;

        try
        {
            task.Wait(TimeSpan.FromSeconds(10));
        }
        catch (AggregateException)
        {
            // The monitor reports its own failures through the queue.
        }
    }

    /// <summary>Stops everything, waits for in-flight readers, then releases the login and sockets.</summary>
    public void Dispose()
    {
        Stop();
        _readersDone.Wait(TimeSpan.FromSeconds(10));
        _poller?.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(5));
        _notify?.Dispose();
        _life.Dispose();
        _readersDone.Dispose();
    }
}
