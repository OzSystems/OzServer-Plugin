using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using VatSysExtensions.Alerts;
using vatsys;

namespace OzServerPlugin;

// Shows "TAS" in a flight's label, where vatSys shows RAM, while its filed TAS looks wrong
// (TasLeg.OutBy). Only TasMonitor calls this, for flights this controller tracks.
//
// Lowest priority (P4) and no sound. The label has room for one alert, and vatSys picks it: those not
// yet acknowledged first, by priority - so a new STCA or RAM shows over TAS, but TAS over a RAM
// already acknowledged. It clears itself. A click on it in the label acknowledges it, as with RAM, and
// another takes it off until the flight is next out.
sealed class TasAlerts
{
    const string Text = "TAS";

    // One flight, as TasMonitor found it.
    public struct Check
    {
        // How far out it was at its last waypoint, or null to show nothing.
        public int? OutBy;
        public int? Tas;
        public TasLeg Leg;
    }

    readonly HashSet<string> _showing = new(StringComparer.OrdinalIgnoreCase);
    IDisposable? _alerts;

    // As plugins load, on the UI thread. vatSys draws its labels on a thread of their own, and the
    // drawing code must not be patched while it is running. For the same reason the patch is never
    // taken off: with no alerts it changes nothing.
    public void Start()
    {
        try
        {
            HarmonyLoader.Install();
            _alerts = Create();
        }
        catch (Exception ex)
        {
            ActionLog.Log("Tas", $"TAS will not be shown in labels: {ex.GetType().Name}: {ex.Message}", new { action = "tas_alerts_off" });
        }
    }

    // Kept apart: compiling a method loads what it uses, and this uses Harmony.
    [MethodImpl(MethodImplOptions.NoInlining)]
    static IDisposable Create()
    {
        var alerts = new AlertService("org.ozserver.plugin", new Logger());
        alerts.Start();
        return alerts;
    }

    // Every flight checked this time. One that is missing - handed off, landed, out of coverage - is
    // no longer shown. From any thread; the alerts are changed on the UI thread, where the clicks on
    // them arrive, and in the order asked for.
    public void Update(IReadOnlyDictionary<string, Check> checks)
    {
        if (_alerts == null)
            return;

        MMI.InvokeOnGUI(() =>
        {
            try
            {
                // Disabled or disconnected since the flights were checked: shown now, nothing would
                // take them off.
                Apply(OzServerMode.FlightFeaturesOff || !Network.IsConnected ? new Dictionary<string, Check>() : checks);
            }
            catch (Exception ex)
            {
                ActionLog.Log("Tas", $"Couldn't show TAS in the labels: {ex.Message}");
            }
        });
    }

    public void Clear() => Update(new Dictionary<string, Check>());

    void Apply(IReadOnlyDictionary<string, Check> checks)
    {
        foreach (var callsign in _showing.Where(callsign => !checks.ContainsKey(callsign)).ToList())
            Hide(callsign, "no longer checked");

        foreach (var pair in checks)
        {
            var showing = _showing.Contains(pair.Key);
            if (pair.Value.OutBy is { } delta && !showing)
                Show(pair.Key, delta, pair.Value);
            else if (pair.Value.OutBy == null && showing)
                Hide(pair.Key, pair.Value.Tas == pair.Value.Leg.Last?.Tas ? "within two minutes at its last waypoint" : "TAS changed");
        }
    }

    void Show(string callsign, int delta, Check check)
    {
        _showing.Add(callsign);
        ((IAlertService)_alerts!).Activate(new CustomAlert(callsign, callsign, Text, AlertPriority.P4) { CanCancel = true });
        TasLeg.Result last = check.Leg.Last!, previous = check.Leg.Previous!;
        ActionLog.Log("Tas", $"{callsign} was {Out(previous)} at {previous.Waypoint} and {Out(last)} at {last.Waypoint}, at TAS {check.Tas} - TAS shown in its label", new
        {
            action = "tas_alert",
            fdr_callsign = callsign,
            delta_seconds = delta,
            tas = check.Tas,
            waypoints = new[] { previous, last }.Select(r => new { waypoint = r.Waypoint, eto = r.Eto, ato = r.Ato, start = r.Start, delta_seconds = r.DeltaSeconds }).ToArray()
        });
    }

    static string Out(TasLeg.Result result) => $"{Math.Abs(result.DeltaSeconds)}s {(result.DeltaSeconds > 0 ? "late" : "early")}";

    void Hide(string callsign, string why)
    {
        _showing.Remove(callsign);
        ((IAlertService)_alerts!).Deactivate(callsign);
        ActionLog.Log("Tas", $"TAS taken off {callsign}'s label: {why}", new { action = "tas_alert_cleared", fdr_callsign = callsign, reason = why });
    }

    // The library's log, in the plugin's own.
    sealed class Logger : ILogger
    {
        static readonly Regex Placeholder = new(@"\{\w+\}");

        static void Write(string message, object?[] args, Exception? ex = null)
        {
            var next = 0;
            var text = Placeholder.Replace(message, m => next < args.Length ? args[next++]?.ToString() ?? "" : m.Value);
            ActionLog.Log("Tas", ex == null ? text : $"{text}: {ex.GetType().Name}: {ex.Message}");
        }

        public void LogInformation(string message, params object?[] args) => Write(message, args);
        public void LogWarning(string message, params object?[] args) => Write(message, args);
        public void LogWarning(Exception exception, string message, params object?[] args) => Write(message, args, exception);
        public void LogError(Exception exception, string message, params object?[] args) => Write(message, args, exception);
    }
}
