using System.Globalization;

namespace EtabExtension.CLI.Shared.Infrastructure.Etabs.Session;

/// <summary>
/// Evidence line L2 of the cloud-licence card (R10): while ETABS starts, every time the set of
/// visible top-level windows of the owned pid changes, one line per window that is new to the
/// set - <c>startup window: title='..' class='..' owner=&lt;0|1&gt; enabled=&lt;0|1&gt;
/// msSinceStart=&lt;n&gt;</c>; a window whose handle left the set writes
/// <c>startup window gone: ..</c> with the same fields, and a set that became empty writes
/// <c>startup window set empty: msSinceStart=&lt;n&gt;</c>. At most <see cref="LineCap"/> lines per launch, then one
/// "trace capped" line. A failed scan is logged once (card K4). Observation only: it never
/// decides anything.
/// </summary>
public sealed class StartupWindowTrace(TextWriter diagnostics)
{
    /// <summary>The most window lines one launch may write.</summary>
    public const int LineCap = 40;

    private HashSet<WindowState> _previous = [];
    private bool _capped;
    private bool _scanFailureLogged;

    /// <summary>Window lines written so far (the cap line not included).</summary>
    public int Lines { get; private set; }

    private readonly record struct WindowState(nint Handle, string Title, string ClassName, bool Owned, bool Enabled);

    /// <summary>Records one scan of <paramref name="visible"/>; writes a line per window new to the set.</summary>
    public void Observe(IReadOnlyList<StartupWindow> visible, Func<nint, bool> isEnabled, TimeSpan sinceStart)
    {
        ArgumentNullException.ThrowIfNull(visible);
        ArgumentNullException.ThrowIfNull(isEnabled);

        var current = new HashSet<WindowState>();
        var ordered = new List<WindowState>(visible.Count);
        foreach (var window in visible)
        {
            bool enabled;
            try
            {
                enabled = isEnabled(window.Handle);
            }
#pragma warning disable CA1031 // evidence only
            catch (Exception)
#pragma warning restore CA1031
            {
                enabled = false;
            }

            var state = new WindowState(window.Handle, window.Title, window.ClassName, window.Owner != nint.Zero, enabled);
            if (current.Add(state))
            {
                ordered.Add(state);
            }
        }

        if (current.SetEquals(_previous))
        {
            return;
        }

        var ms = ((long)sinceStart.TotalMilliseconds).ToString(CultureInfo.InvariantCulture);
        var handlesNow = current.Select(state => state.Handle).ToHashSet();

        // Removals first: a window whose handle is gone from the set (a state change of a window
        // that is still there is written as its new state below).
        foreach (var state in _previous.Where(state => !handlesNow.Contains(state.Handle)))
        {
            if (!TryTakeLine())
            {
                break;
            }

            diagnostics.WriteLine($"startup window gone: {Describe(state)} msSinceStart={ms}");
        }

        foreach (var state in ordered.Where(state => !_previous.Contains(state)))
        {
            if (!TryTakeLine())
            {
                break;
            }

            diagnostics.WriteLine($"startup window: {Describe(state)} msSinceStart={ms}");
        }

        if (current.Count == 0 && TryTakeLine())
        {
            diagnostics.WriteLine($"startup window set empty: msSinceStart={ms}");
        }

        _previous = current;
    }

    private static string Describe(WindowState state) =>
        $"title='{EtabsApiDiagnosticFormatter.Bounded(state.Title)}' " +
        $"class='{EtabsApiDiagnosticFormatter.Bounded(state.ClassName)}' " +
        $"owner={(state.Owned ? 1 : 0)} enabled={(state.Enabled ? 1 : 0)}";

    // One line of the cap, or - once - the "capped" line and false.
    private bool TryTakeLine()
    {
        if (Lines < LineCap)
        {
            Lines++;
            return true;
        }

        if (!_capped)
        {
            _capped = true;
            diagnostics.WriteLine($"startup window trace capped at {LineCap} lines");
        }

        return false;
    }

    /// <summary>A window scan failed: "no evidence", written once per launch (card K4).</summary>
    public void ScanFailed(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        if (_scanFailureLogged)
        {
            return;
        }

        _scanFailureLogged = true;
        diagnostics.WriteLine(
            $"startup window scan failed: {EtabsApiDiagnosticFormatter.Bounded(exception.Message)}");
    }
}
