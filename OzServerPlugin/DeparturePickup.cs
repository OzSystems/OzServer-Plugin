using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using vatsys;

namespace OzServerPlugin;

// A departure goes to its departure controller without a flash.
//
// As a flight departs, vatSys (FDP2.FDRDeparted) offers it to whoever controls its sector, flashing
// for two minutes. It accepts the offer itself, in the same step, only when the aircraft is inside
// the first sector on that controller's list. So with MDN alone every departure was picked up, and
// with MAE, MDS and MDN the same departure flashed.
//
// A Harmony postfix on that method accepts the rest the same way, before the offer is ever drawn:
// those OzServer has settled for this controller (DepartureAuthority.IsForMe). Any other flight vatSys
// offers still flashes, and so does every handoff from another controller. Where the postfix can't be
// placed, or the flight wasn't settled in time, DepartureHandoff accepts it a moment later.
public static class DeparturePickup
{
    const string HarmonyId = "org.ozserver.departure-pickup";

    static Func<FDP2.FDR, bool>? _isForMe;

    public static void Install(Func<FDP2.FDR, bool> isForMe)
    {
        _isForMe = isForMe;
        try
        {
            HarmonyLoader.Install();
            Patch();
            ActionLog.Log("DepHandoff", "This controller's departures are picked up without a flash", new { action = "departure_pickup_installed" });
        }
        catch (Exception ex)
        {
            ActionLog.Log("DepHandoff", $"This controller's departures may flash before they are picked up ({ex.GetType().Name}: {ex.Message})",
                new { action = "departure_pickup_unavailable" });
        }
    }

    // Kept apart: compiling a method loads what it uses, and this uses Harmony.
    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Patch()
    {
        var original = typeof(FDP2).GetMethod("FDRDeparted", BindingFlags.NonPublic | BindingFlags.Static, null,
                           new[] { typeof(FDP2.FDR), typeof(bool) }, null)
                       ?? throw new MissingMethodException("FDP2.FDRDeparted");
        new Harmony(HarmonyId).Patch(original, postfix: new HarmonyMethod(typeof(DeparturePickup), nameof(AfterDeparted)));
    }

    // On whichever thread vatSys departs the flight, where it accepts one itself. __0: the flight.
    static void AfterDeparted(FDP2.FDR __0)
    {
        try
        {
            if (__0 != null && IsOffered(__0) && _isForMe?.Invoke(__0) == true)
                Accept(__0, "at_departure");
        }
        catch (Exception ex)
        {
            ErrorThrottle.Report("departure-pickup", $"Couldn't pick up a departure: {ex.Message}", ex);
        }
    }

    internal static bool IsOffered(FDP2.FDR fdr) => fdr.State == FDP2.FDR.FDRStates.STATE_HANDOVER_FIRST && !fdr.IsTracked;

    internal static void Accept(FDP2.FDR fdr, string when)
    {
        var sector = fdr.ControllingSector?.Name;
        MMI.AcceptJurisdiction(fdr);
        ActionLog.Log("DepHandoff", $"Picked up {fdr.Callsign} on departure from {fdr.DepAirport}, without asking", new
        {
            action = "departure_picked_up",
            when,
            fdr_callsign = fdr.Callsign,
            dep_airport = fdr.DepAirport,
            sector,
            state = fdr.State.ToString()
        });
    }
}
