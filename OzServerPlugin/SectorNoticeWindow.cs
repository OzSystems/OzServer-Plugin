using System;

namespace OzServerPlugin;

// A one-way notice: something has already happened and the controller is being told about it -
// applied sector changes, a denied request, a sector that could not be assumed. There is nothing
// to answer, so it has one OK button, and the title bar's close button does the same thing.
// The update notice is the exception: it asks Yes or No.
//
// Shown non-modally, as SectorConflictPromptWindow is: a modal dialog blocks the vatSys UI thread
// while the controller is working traffic.
public class SectorNoticeWindow : SectorMessageWindow
{
    public SectorNoticeWindow(string message, string caption) : base(message, caption)
    {
        Name = nameof(SectorNoticeWindow);

        AddButton("OK", Close);
    }

    // A notice that ends in a Yes/No question - the update notice, asking whether to restart
    // vatSys. No and the title bar's close button both just close it. Yes leaves the window open:
    // if the action is backed out of, the question is still there.
    public SectorNoticeWindow(string message, string caption, Action onYes) : base(message, caption)
    {
        Name = nameof(SectorNoticeWindow);

        AddButton("Yes", onYes);
        AddButton("No", Close);
    }
}
