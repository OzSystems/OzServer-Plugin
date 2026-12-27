using System;
using System.Collections.Generic;
using System.Reflection;
using System.Windows.Forms;
using Timer = System.Windows.Forms.Timer;

namespace OzServerPlugin;

// Whose the running WinForms timers are. On 27 Dec ML-BLA_CTR's went from 20 to 164 as its GDI
// objects climbed. A running timer is never collected, and nor is anything its handler can reach, so
// one that is started and forgotten keeps a whole closed window or menu, with its fonts and
// bitmaps, until vatSys exits.
//
// Each running timer has a window of its own, which MemoryBreakdown's walk finds. From that window
// this follows WinForms's private fields to the timer and its handler. Named by handler, by the
// control it is for, and by whether that control has been closed: a closed one is a leak.
public static class TimerBreakdown
{
    const BindingFlags Fields = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

    // Null for a window that isn't a timer's.
    public static string? Describe(IntPtr hwnd)
    {
        try
        {
            var window = NativeWindow.FromHandle(hwnd);
            if (window == null || window.GetType().DeclaringType != typeof(Timer))
                return null;

            if (FieldOf(window, typeof(Timer)) is not Timer timer)
                return "unknown timer";
            if (FieldOf(timer, typeof(EventHandler)) is not EventHandler handler)
                return $"{MemoryBreakdown.Name(timer.GetType())} with no handler";

            var control = ControlOf(handler.Target);
            return Owner(handler.Method) +
                   (control == null ? "" : $" on {MemoryBreakdown.Name(control.GetType())}{(control.IsDisposed ? " (closed)" : "")}");
        }
        catch (Exception)
        {
            return "unknown timer"; // Stopped mid-read.
        }
    }

    // The renderer whose flash timer this window is, when the vatSys menu it draws has been closed
    // and disposed. Null for every other window. See ClosedWindowSweep.
    public static IDisposable? ClosedMenuRenderer(IntPtr hwnd)
    {
        var window = NativeWindow.FromHandle(hwnd);
        if (window == null || window.GetType().DeclaringType != typeof(Timer) ||
            FieldOf(window, typeof(Timer)) is not Timer timer ||
            FieldOf(timer, typeof(EventHandler)) is not EventHandler { Target: ToolStripRenderer renderer })
            return null;

        return renderer.GetType().Assembly == typeof(vatsys.MMI).Assembly &&
               ControlOf(renderer) is ToolStrip { IsDisposed: true }
            ? renderer as IDisposable
            : null;
    }

    // "Assembly:Type.Method". A lambda's type is compiler-made, so the class it was written in is
    // named as well.
    static string Owner(MethodInfo method)
    {
        var type = method.DeclaringType;
        if (type == null)
            return method.Name;
        var outer = type;
        while (outer.DeclaringType != null)
            outer = outer.DeclaringType;
        return $"{MemoryBreakdown.Name(outer)}.{method.Name}";
    }

    // The control a handler is for: the object it runs on, or the first one that object holds,
    // which covers helpers such as vatSys's MenuRenderer and lambdas.
    static Control? ControlOf(object? target)
    {
        if (target is null or Control)
            return target as Control;

        for (var type = target.GetType(); type != null && type != typeof(object); type = type.BaseType)
        {
            foreach (var field in type.GetFields(Fields))
            {
                if (typeof(Control).IsAssignableFrom(field.FieldType) && field.GetValue(target) is Control control)
                    return control;
            }
        }
        return null;
    }

    // By type, not name: the names differ between WinForms versions.
    static object? FieldOf(object from, Type fieldType)
    {
        for (var type = from.GetType(); type != null && type != typeof(object); type = type.BaseType)
        {
            foreach (var field in type.GetFields(Fields))
            {
                if (field.FieldType == fieldType && field.GetValue(from) is { } value)
                    return value;
            }
        }
        return null;
    }
}
