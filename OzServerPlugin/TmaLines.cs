using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Windows.Forms;
using vatsys;
using Timer = System.Windows.Forms.Timer;

namespace OzServerPlugin;

// Puts the rest of a terminal area's lines on the VSCS of whoever logs on to one of its approach or
// departure positions, under their own: ML_DEP gets ML_APP, ML-S_DEP, AV_APP and ML-R_APP. Taking or
// asking for a sector is a press of Transmit on its line, and a line that is not on the panel has to be
// found and added first.
//
// vatSys loads the logon station and the stations AFV lists under it (Audio.LoadFrequencies), which
// for ML_APP is the whole of Melbourne and for ML_DEP is ML_DEP alone.
//
// The lines are added idle: nothing is transmitted on, received or claimed. Once per connection, so one
// the controller takes off stays off. vatSys holds eight lines, which Sydney fills without its two
// director positions (NotAdded); past eight, those the profile lists first are kept.
//
// Not while VatpacPlugin's own sector handling is running (VatpacSectors.Quiet): it takes a held
// sector whose line is idle on the panel out of vatSys, with its tags - see VscsLines.KeepsOwnLine.
//
// Everything here runs on vatSys's UI thread.
static class TmaLines
{
    // One at a time, so they come in order: each is looked up on AFV's server, and a station AFV does
    // not know answers with nothing at all.
    static readonly TimeSpan LineWait = TimeSpan.FromSeconds(6);

    // Never added for anyone else: Sydney's directors, seldom staffed, which would push Richmond and
    // Western Sydney off the panel.
    static readonly HashSet<string> NotAdded = new(StringComparer.OrdinalIgnoreCase) { "SY-D_APP", "SY-DE_APP" };

    static readonly Queue<string> _toLoad = new();
    static readonly List<string> _loaded = new();
    static string? _awaited;
    static DateTime _awaitedUntil;
    static bool _done;
    static Timer? _timer;

    public static void Initialise()
    {
        // Queued behind the event: adding a line from inside it raises it again.
        Audio.VSCSFrequenciesChanged += (_, _) => Defer(Step);
        Network.Disconnected += (_, _) => Defer(Reset);
    }

    static void Defer(Action action)
    {
        if (Application.OpenForms["MainForm"] is Control { IsHandleCreated: true } mainForm)
            mainForm.BeginInvoke(UiThread.Guard(action));
    }

    static void Reset()
    {
        _toLoad.Clear();
        _loaded.Clear();
        _awaited = null;
        _done = false;
        StopTimer();
    }

    // The other stations of the terminal area `station` is a position of, in the profile's order: the
    // largest position that lists its sector among nothing but TMA sectors. WS_APP is one of Walton's
    // and one of Sydney's, and SY_APP one of Sydney's and of Gundagai's, an enroute position.
    public static List<string> StationsWith(string? station)
    {
        var own = SectorsVolumes.Sectors.FirstOrDefault(s => string.Equals(s.Callsign, station, StringComparison.OrdinalIgnoreCase));
        if (own == null || !PrimaryPosition.IsTmaSector(own) || !LogicalPositions.Loaded)
            return new List<string>();

        var area = LogicalPositions.Positions
            .Where(p => p.Type == LogicalPositions.PositionTypes.ASD && p.Sectors != null)
            .Select(p => p.Sectors.Where(s => s != null).ToList())
            .Where(sectors => sectors.Any(s => s.Equals(own)) && sectors.All(PrimaryPosition.IsTmaSector))
            .OrderByDescending(sectors => sectors.Count)
            .FirstOrDefault();

        return (area ?? new List<SectorsVolumes.Sector>())
            .Select(s => s.Callsign)
            .Where(callsign => !string.Equals(callsign, station, StringComparison.OrdinalIgnoreCase) && !NotAdded.Contains(callsign))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    static void Step()
    {
        if (OzServerMode.Disabled || !Network.IsConnected || NetworkIdentity.IsObserver)
            return;

        if (!_done)
        {
            // vatSys adds the logon station's line and its group in one go, once AFV is up. Waiting for
            // it keeps their own at the top.
            var own = PositionCallsign.OwnConnection;
            if (!Audio.IsAFVConnected || own == null || !OnPanel(own))
                return;
            _done = true;

            var stations = StationsWith(own);
            if (stations.Count == 0)
                return;
            if (!VatpacSectors.Quiet)
            {
                ActionLog.Log("Primary", $"Left {string.Join(", ", stations)} off the VSCS - VatpacPlugin's sector handling is running",
                    new { action = "tma_lines_skipped_vatpac", own_callsign = Network.Callsign });
                return;
            }
            foreach (var station in stations.Where(station => !OnPanel(station)))
                _toLoad.Enqueue(station);
        }

        if (_awaited != null)
        {
            if (OnPanel(_awaited))
                _loaded.Add(_awaited);
            else if (DateTime.UtcNow < _awaitedUntil)
                return;
            else
                ActionLog.Log("Primary", $"No VSCS line for {_awaited} - AFV did not return one",
                    new { action = "tma_line_not_found", station = _awaited });
            _awaited = null;
        }

        while (_toLoad.Count > 0)
        {
            var station = _toLoad.Dequeue();
            if (OnPanel(station) || VscsLines.IsPending(station))
                continue;

            if (Audio.VSCSFrequencies.Count + VscsLines.StillToCome(_toLoad.Prepend(station)) >= VscsLines.MaxLines)
            {
                ActionLog.Log("Primary", $"VSCS full - {string.Join(", ", _toLoad.Prepend(station))} not added",
                    new { action = "tma_lines_full", not_added = _toLoad.Prepend(station).ToArray() });
                _toLoad.Clear();
                break;
            }

            _awaited = station;
            _awaitedUntil = DateTime.UtcNow + LineWait;
            StartTimer();
            Load(station);
            return;
        }

        StopTimer();
        if (_loaded.Count == 0)
            return;
        ActionLog.Log("Primary", $"Added to the VSCS: {string.Join(", ", _loaded)} - the rest of {PositionCallsign.OwnConnection}'s TMA",
            new { action = "tma_lines_added", own_callsign = Network.Callsign, lines = _loaded.ToArray() });
        _loaded.Clear();
    }

    static bool OnPanel(string station) =>
        Audio.VSCSFrequencies.Any(f => string.Equals(f.Name, station, StringComparison.OrdinalIgnoreCase));

    static readonly FieldInfo? AudioInstance = typeof(Audio).GetField("Instance", BindingFlags.NonPublic | BindingFlags.Static);
    static readonly MethodInfo? LoadFrequencies = typeof(Audio).GetMethod("LoadFrequencies",
        BindingFlags.NonPublic | BindingFlags.Instance, null, new[] { typeof(string), typeof(bool), typeof(bool) }, null);

    // Audio.LoadFrequency, but as vatSys loads the logon station (firstLoad): one AFV does not know is
    // passed over rather than put in the Errors window. The controller did not ask for it.
    static void Load(string station)
    {
        if (LoadFrequencies != null && AudioInstance?.GetValue(null) is { } audio)
            LoadFrequencies.Invoke(audio, new object[] { station, false, true });
        else
            Audio.LoadFrequency(station, false);
    }

    static void StartTimer()
    {
        if (_timer != null)
            return;
        _timer = new Timer { Interval = 1000 };
        _timer.Tick += (_, _) => UiThread.Guard(Step)();
        _timer.Start();
    }

    static void StopTimer()
    {
        _timer?.Stop();
        _timer?.Dispose();
        _timer = null;
    }
}
