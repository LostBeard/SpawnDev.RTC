using SpawnDev.SpawnJS;
using SpawnDev.SpawnJS.JSObjects;
using System.Net.NetworkInformation;

namespace SpawnDev.RTC.Signaling;

/// <summary>
/// Says when connections may have died unnoticed: the network came back or changed, a page is looked at again (a phone stops it in the background), a
/// computer woke up. A socket that such a thing killed can look open for minutes.
/// </summary>
internal static class NetworkWatch
{
    // Several of the events come together (the page is shown, then the network is back).
    private static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(5), Slept = TimeSpan.FromSeconds(20), Hidden = TimeSpan.FromSeconds(5);
    private static readonly object _lock = new();
    private static Action? _changed;
    private static bool _started;
    private static Timer? _settle, _clock;
    private static DateTime _lastTick, _hiddenAt;
    // Kept: the events are theirs.
    private static Window? _window;
    private static Document? _document;
    private static SpawnJSObject? _worker;

    /// <summary>Raised once for events that come together, on any thread.</summary>
    public static event Action Changed
    {
        add { lock (_lock) { _changed += value; if (_started) return; _started = true; } try { Start(); } catch { } }   // without it everything works as before, only later
        remove { lock (_lock) _changed -= value; }
    }

    /// <summary>Raised when the page is being left, in its last moment: only what is done at once still happens. In a browser's page only.</summary>
    public static event Action? Leaving;

    internal static void RaiseLeaving() { foreach (Action one in Leaving?.GetInvocationList() ?? []) { try { one(); } catch { } } }

    internal static void Raise()
    {
        lock (_lock)
        {
            _settle ??= new Timer(_ => { Action? all; lock (_lock) all = _changed; foreach (Action one in all?.GetInvocationList() ?? []) { try { one(); } catch { } } });
            _settle.Change(Settle, Timeout.InfiniteTimeSpan);
        }
    }

    private static void Start()
    {
        if (OperatingSystem.IsBrowser()) { StartInBrowser(); return; }
        _lastTick = DateTime.UtcNow;
        _clock = new Timer(_ =>
        {
            var now = DateTime.UtcNow;   // the wall clock: the others can stand still while a computer sleeps
            if (now - _lastTick > Slept) Raise();
            _lastTick = now;
        }, null, Tick, Tick);
        NetworkChange.NetworkAddressChanged += (_, _) => Raise();
    }

    private static void StartInBrowser()
    {
        var js = SpawnJSRuntime.Instance;
        if (js.WindowThis is { } window)
        {
            _window = window;
            _document = window.Document;
            window.OnOnline += OnOnline;
            window.OnPageShow += OnPageShow;
            window.OnPageHide += OnPageHide;
            if (_document is { } document)
            {
                document.OnVisibilityChange += OnVisibility;
                // Chrome on Android freezes a page after about a minute in the background. When it goes on, this is all it says: no visibilitychange (Galaxy S25, Pixel 9).
                var resume = new ActionEvent<Event>("resume", document.AddEventListener, document.RemoveEventListener);
                resume += OnResume;
            }
        }
        else if (js.DedicateWorkerThis is { } dedicated) { _worker = dedicated; dedicated.OnOnline += OnOnline; }
        else if (js.SharedWorkerThis is { } shared) { _worker = shared; shared.OnOnline += OnOnline; }
    }

    private static void OnResume(Event e) { using (e) Raise(); }
    private static void OnOnline(Event e) { using (e) Raise(); }
    private static void OnPageShow(PageTransitionEvent e) { using (e) if (e.Persisted) Raise(); }
    private static void OnPageHide(PageTransitionEvent e) { using (e) RaiseLeaving(); }
    private static void OnVisibility(Event e)
    {
        using (e)
        {
            if (_document!.VisibilityState == "hidden") _hiddenAt = DateTime.UtcNow;
            else if (_hiddenAt != default && DateTime.UtcNow - _hiddenAt > Hidden) Raise();   // a short look at another tab breaks nothing
        }
    }
}
