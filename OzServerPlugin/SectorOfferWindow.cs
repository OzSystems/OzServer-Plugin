using System;
using System.Collections.Generic;
using System.Linq;

namespace OzServerPlugin;

// Asks which of these sectors to give up, each with a tick box, all ticked to start with - see
// SectorOfferPrompt. Shown non-modally, as SectorConflictPromptWindow is.
public class SectorOfferWindow : SectorMessageWindow
{
    readonly System.Windows.Controls.Button _give;

    // The sectors ticked when Give was pressed. Null when the window was closed any other way.
    public IReadOnlyList<string>? Given { get; private set; }

    public SectorOfferWindow(string message, string caption) : base(message, caption)
    {
        Name = nameof(SectorOfferWindow);

        _give = AddButton("Give Sectors", () =>
        {
            Given = Ticked();
            Close();
        });
        AddButton("Keep All", Close);
    }

    // The sectors to choose from, by name and as they are written out. One already listed keeps its
    // tick as the controller left it.
    public void SetSectors(IReadOnlyList<(string Name, string Text)> sectors)
    {
        MessageView.SetChoices(sectors, ShowWhetherAnyTicked);
        ShowWhetherAnyTicked();
    }

    public void SetMessage(string message) => MessageView.SetMessage(message);

    IReadOnlyList<string> Ticked() => MessageView.TickedChoices().ToList();

    // Giving nothing is Keep All.
    void ShowWhetherAnyTicked() => _give.IsEnabled = Ticked().Count > 0;
}
