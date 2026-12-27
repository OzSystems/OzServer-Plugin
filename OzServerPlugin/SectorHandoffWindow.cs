using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using OzServerPlugin.Wpf;
using vatsys;
using vatSysToolbox;
using FormStartPosition = System.Windows.Forms.FormStartPosition;

namespace OzServerPlugin;

// vatSys's Handoff window (vatsys.HandoffWindow), remade to hand to a sector rather than a
// controller. It opens wherever vatSys's would - the strip's controller field, the label's Handoff
// item, the Flight Plan window, the handoff key - in its place (see HandoffWindowSwap), and looks
// and works the same: a button per handoff sector, the next sector on the route pressed in and
// handed to by Enter, None, Other, and Prev/Next past a page.
//
// What differs is what it lists, and who a sector goes to. vatSys lists every sector and hands to the
// controller logged on as it, so one covered by someone else's extension reads as offline, and handing
// to it drops the aircraft. Here each goes to whoever holds it (HandoffRouting): Moree while Armidale
// is extending over it goes to BN-ARL_CTR. This controller's own are listed after those, tinted with
// the colour of their own tracks, and then the sectors nobody holds, greyed as vatSys greys them;
// neither has anyone to hand to, and pressing one says so. A subsector in the same hands as its
// primary is greyed among them, though pressing it still hands to whoever that is, and for one next
// on the route it is the primary that is pressed in. The line under the buttons says who the sector
// under the mouse goes to.
//
// Like vatSys's, a new window for each handoff. Unlike vatSys's it is not modal - a modal window
// blocks vatSys's UI thread - and closes as soon as it loses focus, as a menu does.
public sealed class SectorHandoffWindow : WpfForm
{
    // vatSys's page: 88 buttons, two of them given up to Prev and Next when there is more than one.
    const int MaxButtons = 88;
    const double ButtonWidth = 60;
    const double ButtonHeight = 23;
    // Other's callsign buttons, as wide as vatSys makes them.
    const double CallsignButtonWidth = 120;

    readonly FDP2.FDR _fdr;
    readonly OzServerOwnershipTracker _tracker;
    readonly FdrSync _fdrSync;
    readonly SectorHandoffView _view;

    // The sectors with who each goes to: online, then this controller's own, then the greyed ones, by
    // name.
    readonly List<(HandoffRouting.Route Route, HandoffRouting.Route? Under)> _sectors;
    // The next sector on the route, or the primary it is worked under: pressed in, and what Enter
    // hands to when somebody holds it. Null when there is none.
    readonly HandoffRouting.Route? _next;
    readonly SectorsVolumes.Sector? _nextSector;

    bool _showingOther;
    int _page;
    bool _activated;

    public SectorHandoffWindow(FDP2.FDR fdr, OzServerOwnershipTracker tracker, FdrSync fdrSync, System.Drawing.Point location)
    {
        _fdr = fdr;
        _tracker = tracker;
        _fdrSync = fdrSync;

        Name = nameof(SectorHandoffWindow);
        Text = "Handoff";
        HasCloseButton = true;
        HasMinimizeButton = false;
        HasMaximizeButton = false;
        MiddleClickClose = true;
        HideOnClose = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        Location = location;

        // StaffedByOthers walks every controller online: once for all the sectors.
        using (PrimaryPosition.OnePass())
        {
            _sectors = HandoffRouting.Sectors(tracker)
                .OrderBy(s => s.Under != null || s.Route.Kind == HandoffRouting.RouteKind.Nobody || s.Route.Dropped ? 2
                    : s.Route.Kind == HandoffRouting.RouteKind.Mine ? 1 : 0)
                .ThenBy(s => s.Route.Target.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            _nextSector = HandoffRouting.NextSector(fdr, tracker);
            if (_nextSector != null)
                _next = HandoffRouting.Primary(_nextSector, tracker, _sectors);
        }

        _view = new SectorHandoffView { Focusable = true };
        _view.PreviewKeyDown += View_PreviewKeyDown;
        // vatSys closes its windows on a middle click (MiddleClickClose); the WPF content takes the
        // click before BaseForm can see it.
        _view.PreviewMouseDown += (_, e) =>
        {
            if (e.ChangedButton == MouseButton.Middle)
                Close();
        };

        LoadSectors();
        SetView(_view, sizeToContent: true);
        FocusWhenShown(_view);
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        // At the cursor, kept on screen, as vatSys places its own.
        MMI.EnsureWindowVisible(this);
    }

    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        _activated = true;
    }

    // Closes like a menu: once it has had focus, clicking anywhere else dismisses it.
    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        if (_activated && !IsDisposed)
            BeginInvoke(new Action(() =>
            {
                if (!IsDisposed && !ContainsFocus)
                    Close();
            }));
    }

    void View_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
        }
        else if (e.Key == Key.Return && !_showingOther && _next != null)
        {
            e.Handled = true;
            HandOffTo(_next);
        }
    }

    // ---- the buttons ------------------------------------------------------------------------

    void LoadSectors()
    {
        _showingOther = false;
        var buttons = _sectors.Select(s => SectorButton(s.Route, s.Under != null)).ToList();
        Fill(buttons);
        ShowDefaultHint();
    }

    void LoadOther()
    {
        _showingOther = true;
        var buttons = HandoffRouting.OtherControllers(_sectors.Select(s => s.Route).ToList()).Select(CallsignButton).ToList();
        Fill(buttons);
        _view.Hint.Text = buttons.Count == 0
            ? "No other controllers online"
            : "Controllers online who hold no sector listed";
    }

    // One page of buttons, then None, Other and - past a page - Prev and Next, as vatSys lays them out.
    void Fill(List<ButtonBase> all)
    {
        var perPage = MaxButtons;
        var paged = all.Count > MaxButtons;
        if (paged)
            perPage -= 2;

        var lastPage = Math.Max(0, (all.Count - 1) / perPage);
        _page = Math.Min(_page, lastPage);

        _view.Buttons.Children.Clear();
        foreach (var button in all.Skip(_page * perPage).Take(perPage))
            _view.Buttons.Children.Add(button);

        _view.Buttons.Children.Add(CommandButton("None", () =>
        {
            MMI.HandoffToNone(_fdr);
            Close();
        }));
        _view.Buttons.Children.Add(CommandButton("Other", () =>
        {
            _page = 0;
            if (_showingOther)
                LoadSectors();
            else
                LoadOther();
        }));

        if (!paged)
            return;

        var prev = CommandButton("Prev", () =>
        {
            _page--;
            Reload();
        });
        prev.IsEnabled = _page > 0;
        var next = CommandButton("Next", () =>
        {
            _page++;
            Reload();
        });
        next.IsEnabled = _page < lastPage;
        _view.Buttons.Children.Add(prev);
        _view.Buttons.Children.Add(next);
    }

    void Reload()
    {
        if (_showingOther)
            LoadOther();
        else
            LoadSectors();
    }

    ButtonBase SectorButton(HandoffRouting.Route route, bool underPrimary)
    {
        // The next sector is a pressed toggle, as in vatSys's window.
        var isNext = _next != null && route.Target.Equals(_next.Target);
        ButtonBase button = isNext ? new ToggleButton { IsChecked = true } : new Button();
        button.Content = Label(route.Target.Name.ToUpperInvariant());
        button.Width = ButtonWidth;
        button.Height = ButtonHeight;
        button.Focusable = false;
        button.ToolTip = Describe(route);
        // Greyed when offline, as in vatSys's window, when worked under its primary, or when its
        // controller cannot be handed to yet.
        if (underPrimary || (!route.CanHandOff && route.Kind != HandoffRouting.RouteKind.Mine))
            button.Foreground = VatSysColours.GetColour(Colours.Identities.NonInteractiveText);
        else if (route.Kind == HandoffRouting.RouteKind.Mine)
            button.Background = OwnBackground();

        button.MouseEnter += (_, _) => _view.Hint.Text = Describe(route);
        button.MouseLeave += (_, _) => ShowDefaultHint();
        button.Click += (_, _) =>
        {
            // A toggle would release itself; the next sector stays pressed in.
            if (button is ToggleButton toggle)
                toggle.IsChecked = true;
            HandOffTo(route);
        };
        return button;
    }

    // This controller's own: the window's background with a tint of the colour of their own tracks,
    // enough to tell them apart without standing out.
    static System.Windows.Media.Brush OwnBackground()
    {
        const double tint = 0.25;
        var background = VatSysColours.GetColour(Colours.Identities.WindowBackground).Color;
        var own = VatSysColours.GetColour(Colours.Identities.Jurisdiction).Color;
        byte Mix(byte from, byte to) => (byte)Math.Round(from + (to - from) * tint);
        var brush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(
            Mix(background.R, own.R), Mix(background.G, own.G), Mix(background.B, own.B)));
        brush.Freeze();
        return brush;
    }

    ButtonBase CallsignButton(NetworkATC atc)
    {
        var button = new Button
        {
            Content = Label(atc.Callsign.ToUpperInvariant(), CallsignButtonWidth),
            Width = CallsignButtonWidth,
            Height = ButtonHeight,
            Focusable = false
        };
        button.Click += (_, _) =>
        {
            if (HandoffRouting.CannotHandOff(_fdr) is { } refusal)
            {
                _view.Hint.Text = refusal;
                return;
            }
            if (HandoffTarget.For(atc.Callsign) is not { } standIn)
            {
                _view.Hint.Text = "No callsign to hand to";
                return;
            }

            _fdrSync.PushNow(_fdr);
            MMI.HandoffJurisdiction(_fdr, standIn);
            ActionLog.Log("Tag", $"Handed {_fdr.Callsign} to {atc.Callsign} (Other)",
                new { action = "sector_handoff_other", fdr_callsign = _fdr.Callsign, to_callsign = atc.Callsign });
            Close();
        };
        return button;
    }

    static Button CommandButton(string text, Action onClick)
    {
        var button = new Button { Content = Label(text), Width = ButtonWidth, Height = ButtonHeight, Focusable = false };
        button.Click += (_, _) => onClick();
        return button;
    }

    // A button's text on one line, centred, less the letters that do not fit, as GenericButton draws
    // it ("AY ADC" reads "AY AD"): the button style wraps text, which put a second word below the
    // button.
    static FrameworkElement Label(string text, double buttonWidth = ButtonWidth)
    {
        var label = new TextBlock
        {
            Text = text,
            TextWrapping = TextWrapping.NoWrap,
            FontFamily = VatSysFont.Family,
            FontWeight = VatSysFont.Weight,
            FontSize = VatSysFonts.Small,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        // Inside the button's bevel and padding: five letters of a sector's name, as in vatSys's.
        var room = buttonWidth - 8;
        label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        while (label.DesiredSize.Width > room && label.Text.Length > 1)
        {
            label.Text = label.Text.Substring(0, label.Text.Length - 1).TrimEnd();
            label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        }
        return new Grid { Children = { label }, Width = room, ClipToBounds = true };
    }

    // ---- handing off ------------------------------------------------------------------------

    void HandOffTo(HandoffRouting.Route shown)
    {
        try
        {
            // Worked out again at the press: who covers a sector can change while the window is up.
            var route = HandoffRouting.Resolve(shown.Target, _tracker);
            if (HandoffRouting.HandOff(_fdr, route, _fdrSync) is { } failure)
            {
                // Left open, saying why, rather than handing the aircraft to nobody as vatSys would.
                _view.Hint.Text = $"{route.Target.Name}: {failure}";
                return;
            }

            Close();
        }
        catch (Exception ex)
        {
            _view.Hint.Text = $"Not handed off: {ex.Message}";
            OzErrors.Add(new Exception($"Couldn't hand {_fdr.Callsign} off: {ex.Message}", ex), "OzServer");
        }
    }

    void ShowDefaultHint()
    {
        if (_showingOther)
            return;
        _view.Hint.Text =
            _next is { CanHandOff: true } ? $"Enter: {Describe(_next)}"
            : _next is { Kind: HandoffRouting.RouteKind.Unreachable } ? $"Next is {Describe(_next)}"
            : _nextSector != null ? $"Next is {_nextSector.Name}: nobody online"
            : "Pick the sector the aircraft is going into";
    }

    // "Handoff to ELW - Owned by YWE": the sector its controller is logged on as, unless that is the
    // one being handed to. A relief controller, logged on as no sector, goes by callsign.
    static string Describe(HandoffRouting.Route route)
    {
        if (!route.CanHandOff)
            return $"{route.Target.Name}: {route.Reason}";

        return $"Handoff to {route.Target.Name}"
               + (route.Address!.Equals(route.Target) ? "" : $" - Owned by {route.Address.Name}");
    }
}
