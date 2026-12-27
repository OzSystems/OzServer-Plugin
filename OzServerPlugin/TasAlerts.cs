using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using VatSysExtensions.Alerts;
using vatsys;

namespace OzServerPlugin;

// Shows "TAS" in a flight's label, where vatSys shows RAM, while TasAlertRule says so. Only TasMonitor
// calls this, for flights this controller tracks.
//
// Lowest priority (P4) and no sound. The label has room for one alert, and vatSys picks it: those not
// yet acknowledged first, by priority - so a new STCA or RAM shows over TAS, but TAS over a RAM
// already acknowledged. It clears itself. A click on it in the label acknowledges it, as with RAM, and
// another takes it off until the flight is next out.
sealed class TasAlerts
{
    const string Text = "TAS";

    readonly Dictionary<string, TasAlertRule> _rules = new(StringComparer.OrdinalIgnoreCase);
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
    public void Update(IReadOnlyDictionary<string, TasAlertRule.Check> checks)
    {
        if (_alerts == null)
            return;

        MMI.InvokeOnGUI(() =>
        {
            try
            {
                // Disabled or disconnected since the flights were checked: shown now, nothing would
                // take them off.
                Apply(OzServerMode.FlightFeaturesOff || !Network.IsConnected ? new Dictionary<string, TasAlertRule.Check>() : checks);
            }
            catch (Exception ex)
            {
                ActionLog.Log("Tas", $"Couldn't show TAS in the labels: {ex.Message}");
            }
        });
    }

    public void Clear() => Update(new Dictionary<string, TasAlertRule.Check>());

    void Apply(IReadOnlyDictionary<string, TasAlertRule.Check> checks)
    {
        foreach (var gone in _rules.Keys.Where(callsign => !checks.ContainsKey(callsign)).ToList())
        {
            if (_rules[gone].Showing != null)
                Hide(gone, "no longer checked");
            _rules.Remove(gone);
        }

        foreach (var pair in checks)
        {
            if (!_rules.TryGetValue(pair.Key, out var rule))
                _rules[pair.Key] = rule = new TasAlertRule();

            var before = rule.Showing;
            var now = rule.Next(pair.Value);
            if (before == null && now is { } delta)
                Show(pair.Key, delta, pair.Value);
            else if (before != null && now == null)
                Hide(pair.Key, pair.Value.Tas == pair.Value.ProjectedTas ? "within limits, or the leg no longer counts" : "TAS changed");
        }
    }

    void Show(string callsign, int delta, TasAlertRule.Check check)
    {
        ((IAlertService)_alerts!).Activate(new CustomAlert(callsign, callsign, Text, AlertPriority.P4) { CanCancel = true });
        ActionLog.Log("Tas", $"{callsign} is {Math.Abs(delta)}s {(delta > 0 ? "late" : "early")} on its estimate at TAS {check.Tas} - TAS shown in its label", new
        {
            action = "tas_alert",
            fdr_callsign = callsign,
            delta_seconds = delta,
            projected_seconds = check.Projected,
            last_waypoint_seconds = check.AtLastWaypoint,
            tas = check.Tas
        });
    }

    void Hide(string callsign, string why)
    {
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
