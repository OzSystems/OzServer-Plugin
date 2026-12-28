using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Forms;
using vatsys;
using Timer = System.Windows.Forms.Timer;

namespace OzServerPlugin;

// Asks this controller whether to give a position's sectors to its own controller, who has logged on
// without the OzServer plugin.
//
// A controller with the plugin requests their position. One without it has no way to ask, and
// OzServer went on listing the sectors as this controller's: ML_APP logged on without the plugin while
// ML_DEP held all of Melbourne approach (28 Dec 2026), was in nobody's sector list, and could only be
// handed aircraft through Other.
//
// Every sector is ticked to start with, and any can be unticked to keep. The ones given are released -
// OzServer then lists them as the other controller's (the API's external-control.ts) - and their VSCS
// lines go to Receive. Open until it is answered, or until there is nothing left to ask: they log off,
// turn out to have the plugin, or the sectors go some other way. Asked once per logon.
//
// Everything here runs on vatSys's UI thread.
public sealed class SectorOfferPrompt
{
    // How long the arrival has to show up as running the plugin before they are taken not to be.
    // Their first call comes within seconds of logging on, and is in the next sync, 3 s behind it.
    static readonly TimeSpan AskAfter = TimeSpan.FromSeconds(20);
    // The list of plugin users is only as good as the last sync.
    static readonly TimeSpan SyncFreshness = TimeSpan.FromSeconds(15);
    const int CheckMs = 2000;

    sealed class Arrival
    {
        public string Callsign = "";
        public DateTime Since = DateTime.UtcNow;
        public SectorOfferWindow? Window;
        // The sectors the window lists.
        public string Shown = "";
        public bool Answered;
    }

    readonly OzServerOwnershipTracker _tracker;
    readonly List<Arrival> _arrivals = new();
    Timer? _timer;

    public SectorOfferPrompt(OzServerOwnershipTracker tracker) => _tracker = tracker;

    // A controller has logged on to a position this controller holds some of.
    public void Arrived(string callsign)
    {
        if (_arrivals.Any(a => Is(a, callsign)))
            return;
        _arrivals.Add(new Arrival { Callsign = callsign });

        if (_timer != null)
            return;
        _timer = new Timer { Interval = CheckMs };
        _timer.Tick += (_, _) => UiThread.Guard(Check)();
        _timer.Start();
    }

    // A later logon under the same callsign is asked about again.
    public void Left(IEnumerable<string> callsigns)
    {
        foreach (var arrival in _arrivals.Where(a => callsigns.Any(callsign => Is(a, callsign))).ToList())
            Forget(arrival, "logged off");
    }

    public void Reset()
    {
        foreach (var arrival in _arrivals.ToList())
            Forget(arrival, null);
    }

    void Check()
    {
        if (OzServerMode.Disabled || !Network.IsConnected)
        {
            Reset();
            return;
        }

        foreach (var arrival in _arrivals.ToList())
        {
            if (arrival.Answered)
                continue;

            if (_tracker.PluginClients?.Contains(arrival.Callsign) == true)
            {
                Forget(arrival, "running OzServer");
                continue;
            }

            if (DateTime.UtcNow - arrival.Since < AskAfter
                || _tracker.PluginClients == null
                || DateTime.UtcNow - _tracker.LastSyncedAt > SyncFreshness)
                continue;

            var sectors = Theirs(arrival.Callsign);
            if (sectors.Count == 0)
            {
                Forget(arrival, "nothing of theirs is held here any more");
                continue;
            }

            Show(arrival, sectors);
        }
    }

    // What this controller holds of their position - never the sector this controller is logged on as.
    List<SectorsVolumes.Sector> Theirs(string callsign) =>
        PrimaryPosition.DefaultSectorsForCurrentSession(callsign)
            .Where(s => !s.IsDummy && _tracker.IsMine(s))
            .Where(s => !string.Equals(s.Callsign, PositionCallsign.OwnConnection, StringComparison.OrdinalIgnoreCase))
            .ToList();

    void Show(Arrival arrival, List<SectorsVolumes.Sector> sectors)
    {
        var shown = string.Join(",", sectors.Select(s => s.Name));
        if (arrival.Window is { IsDisposed: false } && shown == arrival.Shown)
            return;
        arrival.Shown = shown;

        var message = Message(arrival.Callsign, sectors);
        var choices = sectors.Select(s => (s.Name, SectorDescription.Describe(s))).ToList();

        if (arrival.Window is { IsDisposed: false } open)
        {
            open.SetMessage(message);
            open.SetSectors(choices);
            return;
        }

        ActionLog.Log("Primary", $"{arrival.Callsign} is online without OzServer - asking whether to give them {string.Join(", ", sectors.Select(s => s.Name))}",
            new { action = "offer_to_arrival", controller_callsign = arrival.Callsign, sectors = sectors.Select(s => s.Name).ToArray() });

        var window = new SectorOfferWindow(message, "Give sectors");
        window.SetSectors(choices);
        arrival.Window = window;
        window.FormClosed += (_, _) => UiThread.Guard(() =>
        {
            // Closed here rather than by the controller - see Forget.
            if (!ReferenceEquals(arrival.Window, window))
                return;
            arrival.Window = null;
            arrival.Answered = true;
            Answer(arrival.Callsign, window.Given ?? Array.Empty<string>());
        })();

        if (Application.OpenForms["MainForm"] is Form mainForm)
            window.Show(mainForm);
        else
            window.Show();
        window.BringToFront();
    }

    static string Message(string callsign, List<SectorsVolumes.Sector> sectors)
    {
        var nl = Environment.NewLine;
        return $"{callsign} is online without OzServer, and you have {(sectors.Count == 1 ? "their sector" : "their sectors")}." + nl + nl
               + $"Untick any you want to keep. The rest go to {callsign}, and your VSCS goes to Receive on them."
               // As SectorTagHandoff leaves them.
               + (sectors.Any(PrimaryPosition.IsTmaSector) ? nl + nl + "Aircraft in approach sectors stay with you until you hand them off." : "");
    }

    async void Answer(string callsign, IReadOnlyList<string> given)
    {
        try
        {
            // As it is now: a sector can have gone while the window was open.
            var held = Theirs(callsign);
            var giving = held.Where(s => given.Contains(s.Name, StringComparer.OrdinalIgnoreCase)).ToList();
            var kept = held.Where(s => !giving.Contains(s)).Select(s => s.Name).ToArray();
            ActionLog.Log("Primary", giving.Count == 0
                    ? $"Kept {string.Join(", ", kept)} with {callsign} online"
                    : $"Giving {string.Join(", ", giving.Select(s => s.Name))} to {callsign}" + (kept.Length > 0 ? $", keeping {string.Join(", ", kept)}" : ""),
                new { action = giving.Count == 0 ? "offer_kept" : "offer_given", controller_callsign = callsign, given = giving.Select(s => s.Name).ToArray(), kept });
            if (giving.Count == 0)
                return;

            var released = await _tracker.GiveUpAsync(giving);
            VscsLines.ReceiveOn(released, $"given to {callsign}");

            var failed = giving.Where(s => !released.Contains(s)).Select(s => s.Name).ToList();
            if (failed.Count > 0)
                OzErrors.Add(new Exception($"Couldn't give {string.Join(", ", failed)} to {callsign}. Release {(failed.Count == 1 ? "it" : "them")} from the Sectors window."), "OzServer");
        }
        catch (Exception ex)
        {
            OzErrors.Add(new Exception($"Couldn't give sectors to {callsign}: {ex.Message}", ex), "OzServer");
        }
    }

    void Forget(Arrival arrival, string? why)
    {
        _arrivals.Remove(arrival);
        var window = arrival.Window;
        arrival.Window = null;
        if (window is { IsDisposed: false })
        {
            if (why != null)
                ActionLog.Log("Primary", $"No longer asking about giving sectors to {arrival.Callsign} - {why}",
                    new { action = "offer_withdrawn", controller_callsign = arrival.Callsign, why });
            window.Close();
        }

        if (_arrivals.Count > 0)
            return;
        _timer?.Stop();
        _timer?.Dispose();
        _timer = null;
    }

    static bool Is(Arrival arrival, string callsign) => string.Equals(arrival.Callsign, callsign, StringComparison.OrdinalIgnoreCase);
}
