using System;
using System.Runtime.CompilerServices;
using System.Windows.Forms;
using HarmonyLib;
using vatsys;

namespace OzServerPlugin;

// Opens SectorHandoffWindow wherever vatSys would open its own Handoff window.
//
// vatSys opens that window from one place, MMI.OpenHandoffMenu - reached from the strip's controller
// field, the label's Handoff item, the Flight Plan window's Handoff button and the handoff key. A
// Harmony prefix opens OzServer's there instead (see HarmonyLoader for Harmony).
//
// vatSys's own opens, as ever, while OzServer is disabled or has not read who holds what yet, and if
// anything goes wrong: the controller always gets a Handoff window.
public static class HandoffWindowSwap
{
    const string HarmonyId = "org.ozserver.handoff-window";

    static Func<FDP2.FDR, System.Drawing.Point, Form?>? _open;
    static bool _reportedFailure;

    // open builds (but does not show) the window to use instead, or returns null to keep vatSys's.
    public static void Install(Func<FDP2.FDR, System.Drawing.Point, Form?> open)
    {
        _open = open;
        try
        {
            HarmonyLoader.Install();
            Patch();
            ActionLog.Log("Ui", "OzServer's Handoff window opens in place of vatSys's", new { action = "handoff_swap_installed" });
        }
        catch (Exception ex)
        {
            ActionLog.Log("Ui", $"OzServer's Handoff window couldn't take the place of vatSys's ({ex.GetType().Name}: {ex.Message}) - vatSys's own is used",
                new { action = "handoff_swap_unavailable" });
        }
    }

    // Kept apart: compiling a method loads what it uses, and this uses Harmony.
    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Patch()
    {
        var original = typeof(MMI).GetMethod(nameof(MMI.OpenHandoffMenu), new[] { typeof(FDP2.FDR) })
                       ?? throw new MissingMethodException("MMI.OpenHandoffMenu");
        new Harmony(HarmonyId).Patch(original, prefix: new HarmonyMethod(typeof(HandoffWindowSwap), nameof(OpenHandoffMenu)));
    }

    // Returns whether vatSys is to carry on and open its own. __0: the aircraft.
    static bool OpenHandoffMenu(FDP2.FDR __0)
    {
        Form? ours = null;
        try
        {
            // vatSys opens nothing for an aircraft this controller may not hand off.
            if (OzServerMode.Disabled || _open == null || __0 == null || !__0.HavePermission)
                return true;

            ours = _open(__0, Cursor.Position);
            if (ours == null)
                return true;

            // Once the click or key that asked for it is done with: a menu closing behind the window
            // would take the focus off it.
            var window = ours;
            var owner = Application.OpenForms["MainForm"];
            if (owner is { IsHandleCreated: true, IsDisposed: false })
                owner.BeginInvoke(new Action(() => Show(window, owner)));
            else
                Show(window, null);
            return false;
        }
        catch (Exception ex)
        {
            ReportOnce($"it failed to open: {ex.Message}");
            ours?.Dispose();
            return true;
        }
    }

    // Modal, as vatSys shows its own: returns once it has closed.
    static void Show(Form window, Form? owner)
    {
        try
        {
            using (window)
            {
                if (owner is { IsDisposed: false })
                    window.ShowDialog(owner);
                else
                    window.ShowDialog();
            }
        }
        catch (Exception ex)
        {
            // Too late for vatSys's this time. Its own from here on.
            _open = null;
            window.Dispose();
            ReportOnce($"it failed to show: {ex.Message}");
        }
    }

    static void ReportOnce(string reason)
    {
        if (_reportedFailure)
            return;
        _reportedFailure = true;
        OzErrors.Add(new Exception($"vatSys's own Handoff window is used instead of OzServer's: {reason}."), "OzServer");
    }
}
