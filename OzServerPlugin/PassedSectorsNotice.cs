using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Forms;
using Timer = System.Windows.Forms.Timer;

namespace OzServerPlugin;

// Tells a controller that somebody went offline and their sectors have come to them. OzServer gives
// a departing controller's sectors to whoever covers the airspace, without asking, and nothing said so:
// BN-INL_CTR was given seven when BN_APP logged off (27 Dec 2026).
//
// One window, however many controllers left and however many syncs the sectors arrive over. It closes
// by itself once none of them are still held, as when the controller comes back and is given them.
//
// Everything here runs on vatSys's UI thread.
public sealed class PassedSectorsNotice
{
    // Long enough for the rest to arrive: cover of a controller without the plugin is taken back one
    // claim at a time.
    const int GatherMs = 1500;

    // Sector to the callsign that left it, in the order they came.
    readonly List<(string Sector, string From)> _passed = new();
    readonly Func<string, bool> _isMine;
    SectorNoticeWindow? _window;
    Timer? _gather;

    public PassedSectorsNotice(Func<string, bool> isMine) => _isMine = isMine;

    public void Add(IReadOnlyList<(string Sector, string From)> passed)
    {
        if (passed.Count == 0)
            return;

        _passed.RemoveAll(p => passed.Any(n => n.Sector == p.Sector));
        _passed.AddRange(passed);

        foreach (var group in passed.GroupBy(p => p.From))
            ActionLog.Log("Ownership", $"{string.Join(", ", group.Select(p => p.Sector))} passed here from {group.Key}, who went offline",
                new { action = "sectors_passed_here", sectors = group.Select(p => p.Sector).ToArray(), from_callsign = group.Key });

        if (_gather != null)
            return;
        _gather = new Timer { Interval = GatherMs };
        _gather.Tick += (_, _) => UiThread.Guard(() =>
        {
            StopGathering();
            Show();
        })();
        _gather.Start();
    }

    // After every sync.
    public void Refresh()
    {
        if (_passed.Count == 0)
            return;
        _passed.RemoveAll(p => !_isMine(p.Sector));
        if (_passed.Count == 0)
            Reset();
    }

    public void Reset()
    {
        StopGathering();
        _passed.Clear();
        CloseWindow();
    }

    void StopGathering()
    {
        _gather?.Stop();
        _gather?.Dispose();
        _gather = null;
    }

    void Show()
    {
        Refresh();
        if (_passed.Count == 0)
            return;
        CloseWindow();

        var window = new SectorNoticeWindow(Message(_passed), "Sectors now yours");
        _window = window;
        window.FormClosed += (_, _) => UiThread.Guard(() =>
        {
            // Closed here to be replaced, not read by the controller.
            if (!ReferenceEquals(_window, window))
                return;
            _window = null;
            // Any still being gathered have not been shown yet.
            if (_gather == null)
                _passed.Clear();
        })();

        if (Application.OpenForms["MainForm"] is Form mainForm)
            window.Show(mainForm);
        else
            window.Show();
        window.BringToFront();
    }

    static string Message(IEnumerable<(string Sector, string From)> passed)
    {
        var nl = Environment.NewLine;
        return string.Join(nl + nl, passed.GroupBy(p => p.From).Select(group =>
                   $"{group.Key} went offline. You now have:" + nl + nl
                   + string.Join(nl, group.Select(p => p.Sector).OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                       .Select(name => SectorDescription.Describe(name)))))
               + nl + nl
               + "Aircraft they were tracking have to be taken by hand.";
    }

    void CloseWindow()
    {
        var window = _window;
        _window = null;
        if (window is { IsDisposed: false })
            window.Close();
    }
}
