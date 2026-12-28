using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using vatsys;

namespace OzServerPlugin;

// Shows the enroute sectors other controllers are extending over on vatSys's VSCS Coord page.
//
// vatSys draws a hotline and a coldline for each controller online, named for the position they are
// logged on as. With ML-GUN_CTR extending over BLA, MUN and HUO only GUN is there, and whoever wants
// Benalla has to know that Gundagai has it. Here BLA, MUN and HUO each get their own two buttons as
// well, with who has them underneath in italics: "BLA" over "(GUN)".
//
// Enroute only: the controller is logged on as a CTR, and so is the sector. A sector worked under a
// primary the same controller has gets no button of its own (WOL while they have GUN), as in
// SectorHandoffWindow.
//
// The extra buttons are their controller's own line drawn again. They are never in Audio.VSCSLines:
// vatSys looks a line up there by callsign and type and expects one, and a call is sent to the
// callsign on the line, which has to be the one the controller is logged on with. So they exist only
// while the page is drawn, and a click on one is a click on the real line.
//
// A call lights only the button it was made or answered on; that controller's others look closed, and
// pressing one of those during the call does nothing, rather than hang up. A call coming in shows on
// the controller's own button, as vatSys does not say which sector it is about.
//
// The VSCS Extension (github.com/YuKitsune/VSCSExtension) has a window of its own, and can show this one
// beside it. It reads Audio.VSCSLines, so the extra buttons are here and never there. A call made in its
// window shows here on the controller's own button.
//
// VSCSControlDX is internal and draws the page in one method, so this is done with Harmony patches
// (see HarmonyLoader). Whatever goes wrong, vatSys's own page is what shows.
public static class VscsExtendedSectors
{
    const string HarmonyId = "org.ozserver.vscs-extended-sectors";
    const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

    // One extra button.
    sealed class Extra
    {
        public Extra(VSCSLine real, VSCSLine shown, string heldBy)
        {
            Real = real;
            Shown = shown;
            HeldBy = heldBy;
        }

        // The controller's own line, in Audio.VSCSLines.
        public VSCSLine Real { get; }
        // What the page is given to draw: the same controller and type, with the extended sector.
        public VSCSLine Shown { get; }
        // "(GUN)". This very string is how PaintButton is recognised as drawing an extra button.
        public string HeldBy { get; }
    }

    // The sector of the extra button each call was made or answered on, by its controller's line. A
    // line with a call and nothing here was used by its own button. Concurrent, as vatSys can end a call
    // from another thread.
    static readonly ConcurrentDictionary<VSCSLine, SectorsVolumes.Sector> _pressed = new();
    // Lines to draw as closed, and the closed line whose colour they take.
    static readonly Dictionary<VSCSLine, VSCSLine> _closed = new();
    // The extra buttons among the page's clickspots.
    static readonly Dictionary<object, Extra> _spots = new();

    static OzServerOwnershipTracker? _tracker;
    static bool _failed;

    // Read and written on vatSys's UI thread, where the page is drawn; _stale is set from any.
    static List<Extra> _extras = new();
    static VSCSLine[] _builtFrom = Array.Empty<VSCSLine>();
    static volatile bool _stale = true;

    static ConstructorInfo _newLine = null!;
    static FieldInfo _lineState = null!;
    static FieldInfo _lineSector = null!;
    static FieldInfo _clickspots = null!;
    static FieldInfo _clickspotId = null!;
    static FieldInfo _clickspotArea = null!;
    static FieldInfo _clickspotLeft = null!;
    static MethodInfo _contains = null!;
    static FieldInfo _fontVerySmall = null!;
    static FieldInfo _fontFactory = null!;
    // vatSys's fontVerySmall, slanted. A SharpDX TextFormat, held as an object so that the plugin
    // does not depend on the SharpDX version vatSys ships.
    static object? _italic;

    public static void Install(OzServerOwnershipTracker tracker)
    {
        _tracker = tracker;
        tracker.Refreshed += (_, _) => _stale = true;
        try
        {
            HarmonyLoader.Install();
            Patch();
            ActionLog.Log("Ui", "Extended enroute sectors are shown on the VSCS Coord page", new { action = "vscs_extended_installed" });
        }
        catch (Exception ex)
        {
            ActionLog.Log("Ui", $"Extended enroute sectors can't be shown on the VSCS Coord page ({ex.GetType().Name}: {ex.Message})",
                new { action = "vscs_extended_unavailable" });
        }
    }

    // Kept apart: compiling a method loads what it uses, and this uses Harmony.
    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Patch()
    {
        var control = typeof(Audio).Assembly.GetType("vatsys.VSCSControlDX", true)!;
        var clickspot = typeof(Audio).Assembly.GetType("vatsys.Clickspot", true)!;

        static T Found<T>(T? member, string name) where T : MemberInfo => member ?? throw new MissingMemberException(name);

        _newLine = Found(typeof(VSCSLine).GetConstructor(Any, null, new[] { typeof(NetworkATC), typeof(VSCSLineTypes), typeof(string), typeof(bool) }, null), "VSCSLine constructor");
        _lineState = Found(typeof(VSCSLine).GetField("state", Any), "VSCSLine.state");
        _lineSector = Found(typeof(VSCSLine).GetField("sector", Any), "VSCSLine.sector");
        _clickspots = Found(control.GetField("clickspots", Any), "VSCSControlDX.clickspots");
        _clickspotId = Found(clickspot.GetField("Id", Any), "Clickspot.Id");
        _clickspotArea = Found(clickspot.GetField("Area", Any), "Clickspot.Area");
        _clickspotLeft = Found(clickspot.GetField("TypeMouseLeft", Any), "Clickspot.TypeMouseLeft");
        _contains = Found(_clickspotArea.FieldType.GetMethod("Contains", new[] { typeof(float), typeof(float) }), "Clickspot.Area.Contains");
        _fontVerySmall = Found(control.GetField("fontVerySmall", Any), "VSCSControlDX.fontVerySmall");
        _fontFactory = Found(control.GetField("factory_text", Any), "VSCSControlDX.factory_text");

        var page = Found(control.GetMethod("PaintCoordPage", Any), "VSCSControlDX.PaintCoordPage");
        var text = Found(control.GetMethods(Any).FirstOrDefault(m => m.Name == "GetLineButtonText" && m.GetParameters().Length == 2), "VSCSControlDX.GetLineButtonText");
        var brush = Found(control.GetMethod("GetLineButtonBrush", Any), "VSCSControlDX.GetLineButtonBrush");
        var click = Found(control.GetMethod("OnMouseUp", Any), "VSCSControlDX.OnMouseUp");
        // The overload given a rectangle rather than a column and row; the text under the name is
        // its sixth argument.
        var button = Found(control.GetMethods(Any).FirstOrDefault(m => m.Name == "PaintButton"
                && m.GetParameters() is { Length: 9 } p && p[4].ParameterType == typeof(string) && p[5].ParameterType == typeof(string)),
            "VSCSControlDX.PaintButton");

        var harmony = new Harmony(HarmonyId);
        try
        {
            harmony.Patch(text, postfix: new HarmonyMethod(typeof(VscsExtendedSectors), nameof(ButtonText)));
            harmony.Patch(button, prefix: new HarmonyMethod(typeof(VscsExtendedSectors), nameof(BeforeButton)),
                finalizer: new HarmonyMethod(typeof(VscsExtendedSectors), nameof(AfterButton)));
            harmony.Patch(brush, prefix: new HarmonyMethod(typeof(VscsExtendedSectors), nameof(BeforeBrush)));
            harmony.Patch(click, prefix: new HarmonyMethod(typeof(VscsExtendedSectors), nameof(BeforeClick)));
            // Last: nothing is added to the page until the rest is in place.
            harmony.Patch(page, postfix: new HarmonyMethod(typeof(VscsExtendedSectors), nameof(AfterPage)),
                transpiler: new HarmonyMethod(typeof(VscsExtendedSectors), nameof(ReadLinesFromHere)));
        }
        catch
        {
            harmony.UnpatchAll(HarmonyId);
            throw;
        }
    }

    // ---- the patches, all on vatSys's UI thread while it draws ------------------------------

    // The page reads Audio.VSCSLines twice, for the hotlines and for the coldlines; both read
    // LinesToShow instead.
    static IEnumerable<CodeInstruction> ReadLinesFromHere(IEnumerable<CodeInstruction> instructions)
    {
        var theirs = typeof(Audio).GetProperty(nameof(Audio.VSCSLines))!.GetGetMethod();
        var ours = typeof(VscsExtendedSectors).GetMethod(nameof(LinesToShow), Any)!;
        var code = instructions.ToList();
        var replaced = 0;
        foreach (var instruction in code)
        {
            if ((instruction.opcode == OpCodes.Call || instruction.opcode == OpCodes.Callvirt) && Equals(instruction.operand, theirs))
            {
                instruction.operand = ours;
                replaced++;
            }
        }

        return replaced == 2 ? code : throw new InvalidOperationException($"PaintCoordPage reads the lines {replaced} times, not 2");
    }

    static IList<VSCSLine> LinesToShow()
    {
        var lines = Audio.VSCSLines;
        _closed.Clear();
        _spots.Clear();
        try
        {
            if (_failed || OzServerMode.Disabled)
                return lines;

            if (_stale || !lines.SequenceEqual(_builtFrom))
            {
                _stale = false;
                _extras = Build(lines);
                _builtFrom = lines.ToArray();
            }

            // The call is over, or never started.
            foreach (var line in _pressed.Keys.Where(l => l.State == VSCSLineStates.Closed).ToList())
                _pressed.TryRemove(line, out _);

            foreach (var extra in _extras)
            {
                var lit = PressedExtra(extra.Real) == extra;
                // The field, not the property: setting that raises StateChanged, which draws the page.
                _lineState.SetValue(extra.Shown, lit ? extra.Real.State : VSCSLineStates.Closed);
                if (lit)
                    _closed[extra.Real] = (VSCSLine)_newLine.Invoke(new object?[] { extra.Real.ATC, extra.Real.Type, extra.Real.Name, false });
            }

            return _extras.Count == 0 ? lines : lines.Concat(_extras.Select(e => e.Shown)).ToList();
        }
        catch (Exception ex)
        {
            Fail(ex);
            return lines;
        }
    }

    // The extra button a line's call is on. None once that sector is no longer extended over: the call
    // is then shown on the controller's own button.
    static Extra? PressedExtra(VSCSLine real) =>
        _pressed.TryGetValue(real, out var sector) ? _extras.FirstOrDefault(e => ReferenceEquals(e.Real, real) && e.Shown.Sector.Equals(sector)) : null;

    // The button's colour goes by the line's type and state.
    static void BeforeBrush(ref VSCSLine __0)
    {
        if (_closed.TryGetValue(__0, out var closed))
            __0 = closed;
    }

    // Notes which of a controller's buttons is being pressed, before vatSys acts on their line.
    static void BeforeClick(object __instance, System.Windows.Forms.MouseEventArgs __0)
    {
        if (_failed || __0.Button != System.Windows.Forms.MouseButtons.Left || _spots.Count == 0)
            return;
        try
        {
            var at = new object[] { (float)__0.X, (float)__0.Y };
            var spot = ((IEnumerable)_clickspots.GetValue(__instance)).Cast<object>()
                .FirstOrDefault(s => (bool)_contains.Invoke(_clickspotArea.GetValue(s), at));
            if (spot == null || _clickspotId.GetValue(spot) is not VSCSLine real || !_extras.Any(e => ReferenceEquals(e.Real, real)))
                return;

            _spots.TryGetValue(spot, out var extra);
            if (real.State is VSCSLineStates.Open or VSCSLineStates.Outbound)
            {
                // Not the button the call is on: nothing for vatSys to do. The page is about to be
                // drawn again, with new clickspots.
                if (extra != PressedExtra(real))
                    _clickspotLeft.SetValue(spot, Enum.Parse(_clickspotLeft.FieldType, "Null"));
            }
            else if (extra != null)
            {
                _pressed[real] = extra.Shown.Sector;
                real.StateChanged -= CallEnded;
                real.StateChanged += CallEnded;
            }
            else
                _pressed.TryRemove(real, out _);
        }
        catch (Exception ex)
        {
            Fail(ex);
        }
    }

    // Forgets which button a call was on as it ends. The page does so too when it is drawn, but the VSCS
    // Extension can hide it mid-call, and the next call may be made from there.
    static void CallEnded(object sender, EventArgs e)
    {
        if (sender is not VSCSLine { State: VSCSLineStates.Closed } line)
            return;
        line.StateChanged -= CallEnded;
        _pressed.TryRemove(line, out _);
    }

    // __0: the line. __1: the text under its name - its sector's full name, until here.
    static void ButtonText(VSCSLine __0, ref string __1)
    {
        foreach (var extra in _extras)
        {
            if (ReferenceEquals(extra.Shown, __0))
                __1 = extra.HeldBy;
        }
    }

    // Puts the slanted font in place of vatSys's while an extra button is drawn. __5: the text under
    // the button's name. __state: vatSys's font, to put back.
    static void BeforeButton(object __instance, string __5, out object? __state)
    {
        __state = null;
        try
        {
            if (_failed || !_extras.Any(e => ReferenceEquals(e.HeldBy, __5)))
                return;

            var upright = _fontVerySmall.GetValue(null);
            _italic ??= Slanted(upright, _fontFactory.GetValue(__instance));
            _fontVerySmall.SetValue(null, _italic);
            __state = upright;
        }
        catch (Exception ex)
        {
            Fail(ex);
        }
    }

    // A finalizer, so vatSys's font goes back even when the drawing failed.
    static void AfterButton(object? __state)
    {
        if (__state != null)
            _fontVerySmall.SetValue(null, __state);
    }

    // A click on an extra button is a click on the line it stands for.
    static void AfterPage(object __instance)
    {
        if (_extras.Count == 0)
            return;
        try
        {
            foreach (var spot in (IEnumerable)_clickspots.GetValue(__instance))
            {
                var id = _clickspotId.GetValue(spot);
                if (id is VSCSLine && _extras.FirstOrDefault(e => ReferenceEquals(e.Shown, id)) is { } extra)
                {
                    _clickspotId.SetValue(spot, extra.Real);
                    _spots[spot] = extra;
                }
            }
        }
        catch (Exception ex)
        {
            Fail(ex);
        }
    }

    // ---- which sectors ------------------------------------------------------------------------

    static List<Extra> Build(IEnumerable<VSCSLine> lines)
    {
        var extras = new List<Extra>();
        if (_tracker is not { HasBaseline: true } tracker)
            return extras;

        foreach (var controller in lines
                     .Where(l => !l.External && l.Type is VSCSLineTypes.Hotline or VSCSLineTypes.Coldline)
                     .GroupBy(l => l.Name, StringComparer.OrdinalIgnoreCase))
        {
            var sectors = ExtendedBy(controller.Key, tracker);
            if (sectors.Count == 0)
                continue;

            var heldBy = HeldBy(controller.Key);
            foreach (var line in controller)
            {
                foreach (var sector in sectors)
                {
                    var shown = (VSCSLine)_newLine.Invoke(new object[] { line.ATC, line.Type, sector.Callsign.ToUpperInvariant(), false });
                    _lineSector.SetValue(shown, sector);
                    extras.Add(new Extra(line, shown, heldBy));
                }
            }
        }

        return extras;
    }

    // The enroute sectors a controller has besides the one they are logged on as, less those worked
    // under another they have. None unless they are logged on as a CTR.
    public static List<SectorsVolumes.Sector> ExtendedBy(string callsign, OzServerOwnershipTracker tracker)
    {
        if (!IsCentre(callsign))
            return new List<SectorsVolumes.Sector>();

        var held = Held(callsign, tracker);
        var own = PositionCallsign.SectorOf(callsign);
        return held
            .Where(s => IsCentre(s.Callsign) && !s.Equals(own) && PrimaryPosition.HeldCover(s, held) == null)
            .ToList();
    }

    // "(GUN)", under the name of a sector ML-GUN_CTR is extending over.
    static string HeldBy(string callsign) => $"({PositionCallsign.SectorOf(callsign)?.Name ?? callsign})";

    static List<SectorsVolumes.Sector> Held(string callsign, OzServerOwnershipTracker tracker)
    {
        var controlled = tracker.ControlledByOthers;
        return SectorsVolumes.Sectors
            .Where(s => !s.IsDummy && controlled.TryGetValue(s.Name, out var owner)
                        && string.Equals(owner.Callsign, callsign, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    static bool IsCentre(string? callsign) => callsign?.EndsWith("_CTR", StringComparison.OrdinalIgnoreCase) == true;

    // ---- the slanted font ---------------------------------------------------------------------

    // The same face, weight, size and centring. DirectWrite slants it itself where the font has no
    // italic of its own.
    static object Slanted(object upright, object factory)
    {
        var type = upright.GetType();
        object Read(string property) => type.GetProperty(property)!.GetValue(upright);

        var style = Read("FontStyle").GetType();
        var constructor = type.GetConstructor(new[] { factory.GetType(), typeof(string), Read("FontWeight").GetType(), style, typeof(float) })
                          ?? throw new MissingMethodException("TextFormat constructor");
        var italic = constructor.Invoke(new[] { factory, Read("FontFamilyName"), Read("FontWeight"), Enum.Parse(style, "Italic"), Read("FontSize") });
        foreach (var property in new[] { "TextAlignment", "ParagraphAlignment" })
            type.GetProperty(property)!.SetValue(italic, Read(property));
        return italic;
    }

    // Back to vatSys's own page for the rest of the session.
    static void Fail(Exception ex)
    {
        _failed = true;
        _extras = new List<Extra>();
        _pressed.Clear();
        _closed.Clear();
        _spots.Clear();
        ActionLog.Log("Ui", $"Extended enroute sectors taken off the VSCS Coord page - {ex.GetType().Name}: {ex.Message}",
            new { action = "vscs_extended_failed" });
    }
}
