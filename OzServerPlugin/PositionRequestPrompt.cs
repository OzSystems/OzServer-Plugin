using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace OzServerPlugin;

// One question for everything this controller should have back: their own position when somebody
// else is covering it, and whatever else they held before a reconnect. BN_APP came back after 76
// seconds on 27 Dec 2026 to find BN-INL_CTR holding all seven of their sectors, and asked for each
// one separately, by pressing Transmit on its line.
//
// Open until it is answered or there is nothing left to ask for: closing itself after a minute, as it
// used to, read as a No. The claim pass does not wait for it. A Transmit press on any sector listed
// answers Yes for them all (Send).
//
// The holder still decides. Nothing moves until they accept.
//
// Everything here runs on vatSys's UI thread, except Sending, which is read from anywhere.
public sealed class PositionRequestPrompt
{
    // The callsign a sector can be requested from now, or null when there is nobody to ask: nobody
    // has it, it is this controller's, it has been asked for already, or its holder is not one to ask.
    readonly Func<string, string?> _holderOf;
    readonly Func<IReadOnlyList<string>, Task> _request;

    readonly HashSet<string> _names = new(StringComparer.OrdinalIgnoreCase);
    // Which of them were held before a reconnect, for the wording.
    readonly HashSet<string> _heldBefore = new(StringComparer.OrdinalIgnoreCase);
    // Answered No this session, until a Transmit press on the logon position's line (AskAgain).
    readonly HashSet<string> _declined = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> _sending = new(StringComparer.OrdinalIgnoreCase);

    SectorConflictPromptWindow? _window;
    string _shown = "";

    public PositionRequestPrompt(Func<string, string?> holderOf, Func<IReadOnlyList<string>, Task> request)
    {
        _holderOf = holderOf;
        _request = request;
    }

    public bool Lists(string name) => _names.Contains(name);

    // Asks about these sectors, with whatever is being asked about already.
    public void Offer(IEnumerable<string> names, bool heldBefore)
    {
        var added = names
            .Where(name => !_declined.Contains(name) && !_sending.Contains(name) && _holderOf(name) != null)
            .ToList();
        if (added.Count == 0)
            return;

        foreach (var name in added)
        {
            _names.Add(name);
            if (heldBefore)
                _heldBefore.Add(name);
        }
        Refresh();
    }

    // After every sync: a sector that can no longer be requested is left out, and the window closes with
    // the last of them.
    public void Refresh()
    {
        if (_names.Count == 0)
            return;

        _names.RemoveWhere(name => _holderOf(name) == null);
        if (_names.Count == 0)
        {
            CloseWindow();
            return;
        }
        Show();
    }

    // A Transmit press on `name`. True when it is part of this question, which the press answers, or of
    // a request on its way.
    public bool Send(string name)
    {
        if (_sending.Contains(name))
            return true;
        if (!_names.Contains(name))
            return false;

        SendAll("transmit press on " + name);
        return true;
    }

    // Transmit was pressed on the logon position's own line: an earlier No no longer stands.
    public void AskAgain()
    {
        _declined.Clear();
        _window?.BringToFront();
    }

    public void Reset()
    {
        CloseWindow();
        _names.Clear();
        _heldBefore.Clear();
        _declined.Clear();
        _sending.Clear();
    }

    async void SendAll(string how)
    {
        var names = Ordered();
        var owners = Owners(names);
        CloseWindow();
        _names.Clear();
        foreach (var name in names)
            _sending.Add(name);

        ActionLog.Log("Ownership", $"Requesting {string.Join(", ", names)} from {owners} together - {how}",
            new { action = "own_position_request_confirmed", sectors = names.ToArray(), owners, how });
        try
        {
            await _request(names);
        }
        catch (Exception ex)
        {
            OzErrors.Add(new Exception($"Couldn't request {string.Join(", ", names)}: {ex.Message}", ex), "OzServer");
        }
        finally
        {
            // Wherever the reply was handled.
            OnUiThread(() =>
            {
                foreach (var name in names)
                    _sending.Remove(name);
            });
        }
    }

    static void OnUiThread(Action action)
    {
        if (Application.OpenForms["MainForm"] is Control { IsHandleCreated: true, InvokeRequired: true } mainForm)
            mainForm.BeginInvoke(UiThread.Guard(action));
        else
            UiThread.Guard(action)();
    }

    List<string> Ordered() => _names.OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToList();

    string Owners(IEnumerable<string> names) => string.Join(" and ", names
        .Select(name => _holderOf(name))
        .Where(callsign => callsign != null)
        .Distinct(StringComparer.OrdinalIgnoreCase));

    void Show()
    {
        var names = Ordered();
        var shown = string.Join(",", names.Select(name => name + ":" + _holderOf(name)));
        if (_window is { IsDisposed: false } && shown == _shown)
            return;

        CloseWindow();
        _shown = shown;

        var owners = Owners(names);
        var nl = Environment.NewLine;
        var lead = names.Any(_heldBefore.Contains)
            ? names.Count == 1
                ? $"A sector you held before reconnecting is now with {owners}:"
                : $"{names.Count} sectors you held before reconnecting are now with {owners}:"
            : names.Count == 1
                ? $"Your position is held by {owners}:"
                : $"Your position's {names.Count} sectors are held by {owners}:";
        var message = lead + nl + nl
                      + string.Join(nl, names.Select(name => SectorDescription.DescribeWithOwner(name, _holderOf(name))))
                      + nl + nl
                      + (names.Count == 1 ? "Request it?" : "Request them all together?")
                      + $" Pressing Transmit on {(names.Count == 1 ? "it" : "any of them")} does the same.";

        var window = new SectorConflictPromptWindow(message, "Your sectors are held", "Request Sectors", "No");
        _window = window;
        window.FormClosed += (_, _) => UiThread.Guard(() =>
        {
            // Closed here rather than by the controller: replaced, answered by a press, or out of date.
            if (!ReferenceEquals(_window, window))
                return;
            _window = null;

            if (window.Answer)
            {
                SendAll("confirmed");
                return;
            }

            var declined = Ordered();
            ActionLog.Log("Ownership", $"Not requesting {string.Join(", ", declined)} from {Owners(declined)} - declined",
                new { action = "own_position_request_declined", sectors = declined.ToArray() });
            _declined.UnionWith(declined);
            _names.Clear();
        })();

        if (Application.OpenForms["MainForm"] is Form mainForm)
            window.Show(mainForm);
        else
            window.Show();
        window.BringToFront();
    }

    void CloseWindow()
    {
        var window = _window;
        _window = null;
        if (window is { IsDisposed: false })
            window.Close();
    }
}
