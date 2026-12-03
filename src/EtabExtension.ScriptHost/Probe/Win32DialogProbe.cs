// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using System.Runtime.InteropServices;
using EtabExtension.ScriptHost.Contract;

namespace EtabExtension.ScriptHost.Probe;

/// <summary>
/// The real dialog probe: the visible top-level windows of the dialog class (<c>#32770</c>, the class the
/// helper's watchdog reads, card fact F6) owned by the target pid. Text comes from
/// <c>InternalGetWindowText</c>, which reads the text the system keeps for a window and sends the window NO
/// message, so a hung ETABS cannot hang the watcher and nothing reaches its message queue. The probe has no
/// input, focus or close call (T13, T22 c).
/// </summary>
public sealed class Win32DialogProbe : IDialogProbe
{
    public const string DialogClass = "#32770";

    public DialogInfo? Find(int pid)
    {
        DialogInfo? found = null;
        EnumWindows(
            (hwnd, _) =>
            {
                if (!IsWindowVisible(hwnd) || GetWindowThreadProcessId(hwnd, out var owner) == 0 || owner != (uint)pid || ClassOf(hwnd) != DialogClass)
                {
                    return true;
                }
                var children = new List<string>();
                EnumChildWindows(
                    hwnd,
                    (child, _) =>
                    {
                        var t = TextOf(child);
                        if (t.Length > 0)
                        {
                            children.Add(t);
                        }
                        return true;
                    },
                    0);
                found = new DialogInfo(TextOf(hwnd), string.Join("\n", children), DialogClass, pid);
                return false; // the first dialog is enough: the watcher reports and stops
            },
            0);
        return found;
    }

    private static string ClassOf(nint hwnd)
    {
        var buffer = new char[256];
        var n = GetClassNameW(hwnd, buffer, buffer.Length);
        return n > 0 ? new string(buffer, 0, n) : string.Empty;
    }

    private static string TextOf(nint hwnd)
    {
        var buffer = new char[1024];
        var n = InternalGetWindowText(hwnd, buffer, buffer.Length);
        return n > 0 ? new string(buffer, 0, n) : string.Empty;
    }

    private delegate bool EnumProc(nint hwnd, nint lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumProc callback, nint lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumChildWindows(nint parent, EnumProc callback, nint lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint hwnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hwnd, out uint processId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetClassNameW")]
    private static extern int GetClassNameW(nint hwnd, [Out] char[] className, int maxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int InternalGetWindowText(nint hwnd, [Out] char[] text, int maxCount);
}
