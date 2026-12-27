using System.Text.Json;
using System.Text.Json.Serialization;

namespace AccessRelayStudio.Core;

/// <param name="Source">The add-on's id, or <see cref="StudioNotifications.StudioSource"/>.</param>
internal sealed record StudioNotification(string Id, string Source, string SourceName, NotificationTone Tone, string? Title,
    string Message, string? Key, DateTimeOffset AtUtc, bool Read, bool Quiet, bool OffersPage);

/// <summary>Where a message goes when the user is not looking at Studio.</summary>
internal enum NotificationDelivery { Player, Windows, StudioOnly }

internal enum NotificationPosition
{
    TopLeft, TopCenter, TopRight,
    MiddleLeft, Center, MiddleRight,
    BottomLeft, BottomCenter, BottomRight
}

// Size and margins are in logical pixels. Only the backing plate fades.
internal sealed record NotificationOverlay(int FontSize = 14, int Transparency = 0,
    string? TextColor = null, string? BackgroundColor = null,
    NotificationPosition Position = NotificationPosition.BottomCenter)
{
    internal static readonly NotificationOverlay Default = new();
    internal int Column => (int)Position % 3;
    internal int Row => (int)Position / 3;
    internal double Opacity => (100 - Transparency) / 100d;
    internal bool Valid => FontSize is >= 14 and <= 36 && Transparency is >= 0 and <= 100 &&
        Enum.IsDefined(Position) && ValidColor(TextColor) && ValidColor(BackgroundColor);

    private static bool ValidColor(string? color) => color is null ||
        color.Length == 7 && color[0] == '#' && color.Skip(1).All(char.IsAsciiHexDigit);

    internal static int Offset(int span, int length, int margin, int anchor)
    {
        int space = Math.Max(0, span - length);
        int inset = Math.Min(space / 2, margin);
        return anchor switch { 0 => inset, 2 => space - inset, _ => space / 2 };
    }
}

internal sealed record NotificationSource(string Id, string Name, bool Muted);

/// <summary>The one list behind the bell. Studio, its pages and add-ons all post here. Safe from any thread.</summary>
internal sealed class StudioNotifications : IDisposable
{
    internal const string StudioSource = "studio";
    private const int MaximumItems = 100, MaximumPerSource = 40, MaximumSources = 64;
    private const long MaximumFileBytes = 1024 * 1024;
    // The same message again within this time is one event, such as a warning from every video frame.
    private static readonly TimeSpan RepeatWindow = TimeSpan.FromSeconds(30);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    { Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) } };

    private sealed record Saved(List<StudioNotification>? Items, List<NotificationSource>? Sources,
        NotificationDelivery Delivery = NotificationDelivery.Player, JsonElement? Overlay = null);

    private readonly Lock _gate = new(), _file = new();
    private readonly string? _path;
    private readonly TimeProvider _time;
    // Newest last.
    private readonly List<StudioNotification> _items = [];
    private readonly List<NotificationSource> _sources = [];
    private NotificationDelivery _delivery;
    private NotificationOverlay _overlay = NotificationOverlay.Default;
    private bool _savePending, _disposed;

    /// <summary>The list or a pop-up choice changed. Raised on the caller's thread.</summary>
    internal event Action? Changed;
    /// <summary>A message to show outside Studio's own window. Raised on the caller's thread.</summary>
    internal event Action<StudioNotification>? Delivering;
    internal NotificationDelivery Delivery { get { lock (_gate) return _delivery; } }
    internal NotificationOverlay Overlay { get { lock (_gate) return _overlay; } }

    internal StudioNotifications(string? path, TimeProvider? time = null)
    {
        _path = path; _time = time ?? TimeProvider.System;
        if (path is null) return;
        try
        {
            if (new FileInfo(path) is not { Exists: true, Length: <= MaximumFileBytes }) return;
            if (JsonSerializer.Deserialize<Saved>(File.ReadAllText(path), Json) is not { } saved) return;
            _items.AddRange((saved.Items ?? []).Where(item => item is { Id: not null, Source: not null, SourceName: not null, Message: not null }).TakeLast(MaximumItems));
            _sources.AddRange((saved.Sources ?? []).Where(source => source is { Id: not null, Name: not null }).DistinctBy(source => source.Id).Take(MaximumSources));
            if (Enum.IsDefined(saved.Delivery)) _delivery = saved.Delivery;
            // A damaged style must not discard history or mute preferences.
            if (saved.Overlay?.Deserialize<NotificationOverlay>(Json) is { Valid: true } style) _overlay = style;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
    }

    internal object State()
    {
        lock (_gate) return new { items = _items.AsEnumerable().Reverse().ToArray(),
            sources = _sources.OrderBy(source => source.Name, StringComparer.CurrentCultureIgnoreCase).ToArray(),
            delivery = _delivery, overlay = _overlay };
    }

    /// <summary>What one add-on receives. It cannot post as another add-on or as Studio.</summary>
    internal IPluginNotifications For(string id, string name, bool hasPage) => new Channel(this, id, name, hasPage);

    /// <param name="requested">The user just asked for this answer, so turning the add-on's pop-ups off does not hide it.</param>
    internal void Post(string source, string sourceName, PluginNotification notification, bool requested = false)
    {
        string message = Clean(notification.Message, 500);
        if (message.Length == 0) return;
        string? title = Clean(notification.Title, 120) is { Length: > 0 } text ? text : null;
        string? key = string.IsNullOrWhiteSpace(notification.Key) ? null : notification.Key;
        sourceName = Clean(sourceName, 120) is { Length: > 0 } name ? name : source;
        var tone = Enum.IsDefined(notification.Tone) ? notification.Tone : NotificationTone.Info;
        bool muted, passive = notification.Quiet || notification.LiveOnly, repeated;
        StudioNotification posted;
        lock (_gate)
        {
            if (_disposed) return;
            muted = source != StudioSource && Register(source, sourceName);
            var now = _time.GetUtcNow();
            int same = notification.LiveOnly ? -1 : _items.FindLastIndex(item => item.Source == source && item.Key == key && item.Tone == tone
                && item.Title == title && item.Message == message && now - item.AtUtc < RepeatWindow);
            repeated = same >= 0;
            posted = same >= 0
                ? _items[same] with { AtUtc = now }
                : new StudioNotification(Guid.NewGuid().ToString("N"), source, sourceName, tone, title, message, key, now,
                    Read: passive, passive || muted, notification.OffersPage);
            if (same >= 0) _items.RemoveAt(same);
            if (key is not null) _items.RemoveAll(item => item.Source == source && item.Key == key);
            _items.Add(posted);
            // A busy add-on drops its own oldest messages first, never another's.
            if (_items.Count(item => item.Source == source) > MaximumPerSource) _items.RemoveAt(_items.FindIndex(item => item.Source == source));
            if (_items.Count > MaximumItems) _items.RemoveAt(0);
        }
        Publish();
        if (!repeated && !notification.Quiet && (!muted || requested)) Delivering?.Invoke(posted);
    }

    internal void Withdraw(string source, string key)
    {
        if (!string.IsNullOrWhiteSpace(key)) Change(() => _items.RemoveAll(item => item.Source == source && item.Key == key) > 0);
    }

    internal void Dismiss(string id) => Change(() => _items.RemoveAll(item => item.Id == id) > 0);
    internal void Clear() => Change(() => { bool any = _items.Count > 0; _items.Clear(); return any; });

    /// <summary>Marks one message, or all of them.</summary>
    internal void MarkRead(string? id = null) => Change(() =>
    {
        bool any = false;
        for (int index = 0; index < _items.Count; index++)
            if (!_items[index].Read && (id is null || _items[index].Id == id)) { _items[index] = _items[index] with { Read = true }; any = true; }
        return any;
    });

    internal void SetMuted(string source, bool muted) => Change(() =>
    {
        int index = _sources.FindIndex(item => item.Id == source);
        if (index < 0) throw new InvalidDataException("Choose an add-on that has sent a notification.");
        if (_sources[index].Muted == muted) return false;
        _sources[index] = _sources[index] with { Muted = muted };
        return true;
    });

    internal void SetDelivery(NotificationDelivery delivery) => Change(() =>
    {
        if (_delivery == delivery) return false;
        _delivery = delivery;
        return true;
    });

    internal void SetOverlay(NotificationOverlay overlay) => Change(() =>
    {
        if (!overlay.Valid) throw new InvalidDataException("Choose a valid notification size, color, transparency and position.");
        if (_overlay == overlay) return false;
        _overlay = overlay;
        return true;
    });

    /// <summary>Returns whether the user turned this source's pop-ups off.</summary>
    private bool Register(string source, string name)
    {
        int index = _sources.FindIndex(item => item.Id == source);
        if (index >= 0)
        {
            if (_sources[index].Name != name) _sources[index] = _sources[index] with { Name = name };
            return _sources[index].Muted;
        }
        // Never forget a choice the user made.
        if (_sources.Count >= MaximumSources && _sources.FindIndex(item => !item.Muted) is >= 0 and var oldest) _sources.RemoveAt(oldest);
        _sources.Add(new(source, name, Muted: false));
        return false;
    }

    private void Change(Func<bool> change)
    {
        lock (_gate) if (_disposed || !change()) return;
        Publish();
    }

    private void Publish()
    {
        Changed?.Invoke();
        if (_path is null) return;
        lock (_gate) { if (_savePending || _disposed) return; _savePending = true; }
        _ = Task.Run(async () =>
        {
            await Task.Delay(500).ConfigureAwait(false);
            lock (_gate) { if (_disposed) return; _savePending = false; }
            Save();
        });
    }

    // Losing this history is harmless, so a failed write never interrupts what the user is doing.
    private void Save()
    {
        lock (_file)
        {
            string json;
            lock (_gate) json = JsonSerializer.Serialize(new Saved([.. _items], [.. _sources], _delivery,
                JsonSerializer.SerializeToElement(_overlay, Json)), Json);
            string temporary = _path + ".tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                File.WriteAllText(temporary, json);
                File.Move(temporary, _path!, overwrite: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    public void Dispose()
    {
        bool save;
        lock (_gate) { if (_disposed) return; _disposed = true; save = _savePending; }
        if (save) Save();
    }

    private static string Clean(string? text, int longest)
    {
        text = new string([.. (text ?? "").Select(value => char.IsControl(value) ? ' ' : value)]).Trim();
        if (text.Length <= longest) return text;
        int end = longest - 1;
        return text[..(char.IsHighSurrogate(text[end - 1]) ? end - 1 : end)].TrimEnd() + "…";
    }

    private sealed class Channel(StudioNotifications owner, string id, string name, bool hasPage) : IPluginNotifications
    {
        public void Post(PluginNotification notification)
        {
            if (notification is not null) owner.Post(id, name, notification with { OffersPage = hasPage && notification.OffersPage });
        }
        public void Withdraw(string key) => owner.Withdraw(id, key);
    }
}
