using System.Text;
using System.Text.RegularExpressions;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;
using FlaUI.UIA3;

namespace NetAnything.UiHost;

/// <summary>One request from the tool.</summary>
internal sealed record Request(
    string Op,
    int Pid = 0,
    string? Window = null,
    double TimeoutSeconds = 30,
    string? Click = null,
    string? Type = null,
    string? Text = null,
    string? Select = null,
    string? Item = null,
    string? Check = null,
    string? Uncheck = null,
    string? Key = null,
    string? Menu = null,
    bool Close = false,
    string? Name = null,
    string? ControlType = null,
    int MaxDepth = 12,
    int? Screen = null);

internal sealed record Reply(bool Ok, string[]? Lines = null, string? Error = null);

/// <summary>Finds the app's windows, acts on their elements, and writes their element tree as comparable lines.</summary>
internal sealed class Driver : IDisposable
{
    private readonly UIA3Automation _automation = new();

    // The window in front when the host started, before the app did: a new app takes the front, and it is given back.
    private readonly IntPtr _frontBefore = GetForegroundWindow();
    private int _root;

    // Set once attached; static because the actions that bring the app to the front are.
    private static FrontGuard? _guard;
    private Regex _main = new(".*");
    private System.Windows.Forms.Screen? _screen;

    public void Dispose() => _automation.Dispose();

    public Reply Handle(Request request)
    {
        try
        {
            return request.Op switch
            {
                "attach" => Attach(request),
                "snapshot" => new Reply(true, [.. Snapshot(request.MaxDepth)]),
                "act" => Act(request),
                "close" => CloseAll(),
                _ => new Reply(false, Error: $"unknown operation '{request.Op}'"),
            };
        }
        catch (UiException problem)
        {
            return new Reply(false, Error: problem.Message);
        }
        catch (Exception error)
        {
            // Whatever an app or UI Automation throws fails the request, not the host.
            return new Reply(false, Error: $"{error.GetType().Name}: {error.Message}");
        }
    }

    /// <summary>Waits until the started process, or one below it, shows a window whose title matches.</summary>
    private Reply Attach(Request request)
    {
        _root = request.Pid;
        _guard ??= new FrontGuard(_root, _frontBefore);
        var title = _main = new Regex(request.Window ?? ".*");
        var screens = System.Windows.Forms.Screen.AllScreens;
        if (request.Screen is { } screen)
        {
            _screen = screen >= 1 && screen <= screens.Length
                ? screens[screen - 1]
                : throw new UiException($"there is no screen {screen}; this machine has {screens.Length}");
        }

        var deadline = DateTime.UtcNow.AddSeconds(request.TimeoutSeconds);
        while (DateTime.UtcNow < deadline)
        {
            if (Exited(_root))
            {
                return new Reply(false, Error: "the app exited before showing a window");
            }

            if (Windows().Any(window => title.IsMatch(Read(() => window.Name) ?? "")))
            {
                MoveToScreen();
                // The app starts without taking the front; one that takes it anyway gives it back, so that what is
                // typed on this machine goes to the window that was being used, not into the app.
                GetWindowThreadProcessId(GetForegroundWindow(), out var front);
                if (_frontBefore != IntPtr.Zero && ProcessTree.Of(_root).Contains((int)front))
                {
                    ToFront(_frontBefore, pressAlt: false);
                }

                return new Reply(true);
            }

            Thread.Sleep(200);
        }

        return new Reply(false, Error: $"no window{(request.Window is null ? "" : $" titled like '{request.Window}'")} appeared within {request.TimeoutSeconds} seconds");
    }

    private static bool Exited(int process)
    {
        try
        {
            using var running = System.Diagnostics.Process.GetProcessById(process);
            return running.HasExited;
        }
        catch (ArgumentException)
        {
            return true;
        }
    }

    // The app's top-level windows, in a stable order: by title, then by the order the desktop gives. Windows itself
    // says which windows are the app's: asking UI Automation for the desktop's windows asks every window on it, and
    // one of another app that is slow to answer (a game, an app that hangs) then holds up every step. A window with
    // an owner (a dialog) is left out when its owner is listed, as UI Automation has it inside its owner's.
    private List<AutomationElement> Windows()
    {
        Doing = "reading the process tree";
        var tree = ProcessTree.Of(_root);
        Doing = "listing the windows of the desktop";
        var handles = new List<IntPtr>();
        EnumWindows((handle, _) =>
        {
            GetWindowThreadProcessId(handle, out var process);
            if (IsWindowVisible(handle) && tree.Contains((int)process))
            {
                handles.Add(handle);
            }

            return true;
        }, IntPtr.Zero);
        // UI Automation shows a window that has an owner (a dialog) inside its owner. A window whose owner is not one
        // of these, such as a dialog owned by a hidden window, is read by itself.
        var shown = handles.ToHashSet();
        handles.RemoveAll(handle => GetWindow(handle, Owner) is var owner && owner != IntPtr.Zero && shown.Contains(owner));
        Doing = "reading the app's windows";
        List<AutomationElement> sorted = [.. handles
            .Select(handle => Read(() => _automation.FromHandle(handle)))
            .OfType<AutomationElement>()
            .OrderBy(window => Read(() => window.Name) ?? "", StringComparer.Ordinal)];
        Doing = "";
        return sorted;
    }

    private List<string> Snapshot(int maxDepth)
    {
        var lines = new List<string>();
        foreach (var window in Windows())
        {
            Describe(window, 0, maxDepth, lines);
        }

        return lines;
    }

    // Children whose order is data: rows of a list or table, items of a menu or a tree, tabs.
    private static readonly HashSet<ControlType> Ordered =
        [ControlType.List, ControlType.ComboBox, ControlType.DataGrid, ControlType.Table, ControlType.Tree, ControlType.TreeItem,
         ControlType.Menu, ControlType.MenuBar, ControlType.MenuItem, ControlType.Tab, ControlType.ToolBar, ControlType.StatusBar];

    // One line per element: what a user sees and can change; never handles, runtime ids, positions or sizes. Other
    // children are sorted: WinForms reports a window's controls in z-order, which changes with focus.
    private static void Describe(AutomationElement element, int depth, int maxDepth, List<string> lines)
    {
        var type = Read(() => element.Properties.ControlType.ValueOrDefault);
        // The title bar and its buttons are drawn by Windows, the same for every app.
        if (type == FlaUI.Core.Definitions.ControlType.TitleBar)
        {
            return;
        }

        var line = new StringBuilder(new string(' ', depth * 2)).Append(type.ToString().ToLowerInvariant());
        var id = Read(() => element.Properties.AutomationId.ValueOrDefault);
        if (!string.IsNullOrEmpty(id) && !(id.TrimStart('-') is { Length: > 0 } digits && digits.All(char.IsAsciiDigit)))
        {
            // WinForms gives unnamed controls their window handle as an id (negative when it is large), and the cells
            // of a grid a number of their own that can be larger than an int; both change on every run.
            line.Append(" #").Append(id);
        }

        var name = OneLine(Read(() => element.Properties.Name.ValueOrDefault));
        if (!string.IsNullOrEmpty(name))
        {
            line.Append(" \"").Append(name).Append('"');
        }

        var patterns = element.Patterns;
        if (OneLine(Read(() => patterns.Value.PatternOrDefault?.Value.ValueOrDefault)) is { } value && value != name)
        {
            line.Append(" value=\"").Append(value).Append('"');
        }
        else if (type == ControlType.ComboBox
            && Read(() => patterns.Selection.PatternOrDefault?.Selection.ValueOrDefault) is { Length: > 0 } chosen)
        {
            // A closed WPF combo box has no value of its own; what it shows is its selected item.
            line.Append(" value=\"").Append(string.Join(", ", chosen.Select(item => OneLine(Read(() => item.Properties.Name.ValueOrDefault))))).Append('"');
        }

        if (Read(() => patterns.Toggle.PatternOrDefault?.ToggleState.ValueOrDefault) is { } toggle)
        {
            line.Append(' ').Append(toggle switch { ToggleState.On => "[checked]", ToggleState.Off => "[unchecked]", _ => "[indeterminate]" });
        }

        if (Read(() => patterns.SelectionItem.PatternOrDefault?.IsSelected.ValueOrDefault) == true)
        {
            line.Append(" [selected]");
        }

        if (Read(() => patterns.ExpandCollapse.PatternOrDefault?.ExpandCollapseState.ValueOrDefault) is { } expand and not ExpandCollapseState.LeafNode)
        {
            line.Append(expand == ExpandCollapseState.Expanded ? " [expanded]" : " [collapsed]");
        }

        if (Read(() => element.Properties.IsEnabled.ValueOrDefault) == false)
        {
            line.Append(" [disabled]");
        }

        lines.Add(line.ToString());
        if (depth >= maxDepth)
        {
            return;
        }

        var children = (Read(() => element.FindAllChildren()) ?? []).Select(child =>
        {
            var subtree = new List<string>();
            Describe(child, depth + 1, maxDepth, subtree);
            return subtree;
        }).Where(subtree => subtree.Count > 0);
        if (!Ordered.Contains(type))
        {
            children = children.OrderBy(subtree => string.Join('\n', subtree), StringComparer.Ordinal);
        }

        foreach (var subtree in children.ToList())
        {
            lines.AddRange(subtree);
        }
    }

    // One element, one line: line breaks in a name or a value are written out.
    private static string? OneLine(string? text) => text?.Replace("\r", "\\r", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal);

    // Positions are never compared, so the app's windows can be put on another screen than the one being worked on.
    private void MoveToScreen()
    {
        if (_screen is null)
        {
            return;
        }

        var area = _screen.WorkingArea;
        foreach (var window in Windows())
        {
            Doing = "reading the handle of a window of the app";
            var handle = Read(() => window.Properties.NativeWindowHandle.ValueOrDefault);
            Doing = "reading the place of a window of the app";
            var bounds = Read(() => window.BoundingRectangle);
            if (handle != IntPtr.Zero && !area.Contains(new System.Drawing.Point(bounds.X + 1, bounds.Y + 1)))
            {
                Doing = "asking Windows to move a window of the app";
                SetWindowPos(handle, IntPtr.Zero, area.X + 40, area.Y + 40, 0, 0, NoSize | NoZOrder | NoActivate);
            }
        }

        Doing = "";
    }

    // Brings the app to the front for an action that needs it, then gives the front back to whatever had it. Windows
    // lets a background process take the front only while attached to the input of the one in front.
    private static T InFront<T>(AutomationElement window, Func<T> action)
    {
        using var allowed = _guard?.Allow();
        var before = GetForegroundWindow();
        try
        {
            var handle = Read(() => window.Properties.NativeWindowHandle.ValueOrDefault);
            if (handle != IntPtr.Zero)
            {
                var had = ToFront(handle, pressAlt: true);
                // Keys and mouse clicks go to whatever is in front: never to the window being used instead of the app.
                GetWindowThreadProcessId(GetForegroundWindow(), out var front);
                GetWindowThreadProcessId(handle, out var app);
                if (front != app)
                {
                    throw new UiException($"the app could not be brought to the front for this action ({InFrontNow(had)})");
                }
            }
            else
            {
                Read(() => { window.Focus(); return true; });
            }

            return action();
        }
        finally
        {
            if (before != IntPtr.Zero)
            {
                ToFront(before, pressAlt: false);
            }
        }
    }

    // What holds the front, for the message when the app could not take it: Windows does not let a window of a program
    // that runs with more rights than this one (as administrator) be pushed back, nor the lock screen.
    private static string InFrontNow(bool had)
    {
        var window = GetForegroundWindow();
        if (window == IntPtr.Zero)
        {
            return "no window is in front: the screen may be locked";
        }

        var thread = GetWindowThreadProcessId(window, out var process);
        if (thread == 0)
        {
            return "the window in front closed just then";
        }

        var name = "a program that has ended";
        try
        {
            using var running = System.Diagnostics.Process.GetProcessById((int)process);
            name = running.ProcessName;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
        }

        var current = GetCurrentThreadId();
        var attached = thread == current || AttachThreadInput(current, thread, true);
        if (attached && thread != current)
        {
            AttachThreadInput(current, thread, false);
        }

        return attached
            ? had ? $"a window of {name} took the front back at once" : $"a window of {name} kept the front"
            : $"a window of {name} is in front and does not let go, as a program run as administrator does";
    }

    // Giving the front back never presses Alt: the app is in front then, and Alt would open its menu for whatever is
    // typed next. Attached to the input of the window in front, setting the front needs no key.
    // Says whether the window had the front at any moment, for the message when it does not have it afterwards.
    private static bool ToFront(IntPtr window, bool pressAlt)
    {
        var had = false;
        for (var attempt = 0; attempt < 5 && GetForegroundWindow() != window; attempt++)
        {
            var current = GetCurrentThreadId();
            var front = GetWindowThreadProcessId(GetForegroundWindow(), out _);
            var attached = front != current && AttachThreadInput(current, front, true);
            try
            {
                // Only when that was not enough: a key event from this process lifts Windows' lock on who may take the
                // front. Alt alone does nothing in the window it reaches, unless that window has a menu.
                if (pressAlt && attempt > 0)
                {
                    keybd_event(AltKey, 0, 0, UIntPtr.Zero);
                    keybd_event(AltKey, 0, KeyUp, UIntPtr.Zero);
                }

                BringWindowToTop(window);
                SetForegroundWindow(window);
                had |= GetForegroundWindow() == window;
            }
            finally
            {
                if (attached)
                {
                    AttachThreadInput(current, front, false);
                }
            }

            Thread.Sleep(100);
        }

        return had || GetForegroundWindow() == window;
    }

    private const byte AltKey = 0x12;
    private const uint KeyUp = 0x0002;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern void keybd_event(byte key, byte scan, uint flags, UIntPtr extra);

    // A plain single-line edit box a user could type this text into. WM_SETTEXT skips what typing goes through: a
    // multi-line box does not report the change, and read-only, disabled, numbers-only and length limits are not
    // applied; those boxes, and rich edit boxes, go through UI Automation.
    private static IntPtr? NativeEdit(AutomationElement element, string text)
    {
        var handle = Read(() => element.Properties.NativeWindowHandle.ValueOrDefault);
        if (handle == IntPtr.Zero)
        {
            return null;
        }

        var name = new StringBuilder(256);
        GetClassName(handle, name, name.Capacity);
        var type = name.ToString();
        if (!type.Contains("EDIT", StringComparison.OrdinalIgnoreCase) || type.Contains("RICHEDIT", StringComparison.OrdinalIgnoreCase)
            || !IsWindowEnabled(handle) || !IsWindowEnabled(GetAncestor(handle, RootWindow)) || (GetWindowLong(handle, Style) & (Multiline | ReadOnly | NumbersOnly)) != 0)
        {
            return null;
        }

        return text.Length <= SendMessage(handle, GetLimitText, IntPtr.Zero, IntPtr.Zero).ToInt64() ? handle : null;
    }

    private const uint RootWindow = 2;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr window, uint flags);

    private const int Style = -16;
    private const int Multiline = 0x0004;
    private const int Popup = unchecked((int)0x80000000);
    private const int ReadOnly = 0x0800;
    private const int NumbersOnly = 0x2000;
    private const uint GetLimitText = 0x00D5;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool IsWindowEnabled(IntPtr window);

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(IntPtr window, int index);

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int GetClassName(IntPtr window, StringBuilder name, int capacity);

    private const uint SetText = 0x000C;

    // A native combo box (WinForms, Win32) is set through its own messages, as if the user had picked the item, with
    // no drop-down to open and nothing brought to the front.
    private static bool SelectInNativeComboBox(AutomationElement element, string item)
    {
        var handle = Read(() => element.Properties.NativeWindowHandle.ValueOrDefault);
        if (handle == IntPtr.Zero || Read(() => element.Properties.ControlType.ValueOrDefault) != ControlType.ComboBox)
        {
            return false;
        }

        var index = SendMessage(handle, ComboFindExact, new IntPtr(-1), item);
        if (index.ToInt64() < 0)
        {
            throw new UiException($"no item \"{item}\" in the element");
        }

        SendMessage(handle, ComboSetSelection, index, IntPtr.Zero);
        // The owner hears of the change the way it would from a user: CBN_SELCHANGE in a WM_COMMAND.
        var id = GetDlgCtrlID(handle);
        SendMessage(GetParent(handle), Command, new IntPtr((ComboSelectionChanged << 16) | (id & 0xFFFF)), handle);
        return true;
    }

    private Reply Act(Request request)
    {
        try
        {
            return ActOnce(request);
        }
        finally
        {
            // A window the action opened (a dialog) goes to the same screen.
            Stage = "moving the app's windows to their screen";
            MoveToScreen();
        }
    }

    /// <summary>What an action is busy with, for the message when it does not finish.</summary>
    internal static volatile string Stage = "";

    /// <summary>The call inside that stage that has not come back, where the stage names one.</summary>
    internal static volatile string Doing = "";

    private Reply ActOnce(Request request)
    {
        Stage = "finding the window";
        var window = Window(request.Window);
        Stage = "acting in the window";
        if (request.Key is not null)
        {
            // Keys go to the window in front; only for them, and for drop-down lists, is the app brought there. Every
            // other action goes through UI Automation patterns or a posted message and leaves the front alone.
            return InFront(window, () =>
            {
                PressKeys(request.Key);
                return new Reply(true);
            });
        }

        if (request.Menu is not null)
        {
            // A drop-down menu closes too when its window is not in front.
            return InFront(window, () =>
            {
                OpenMenu(request.Menu, window);
                return new Reply(true);
            });
        }

        if (request.Close)
        {
            window.Patterns.Window.Pattern.Close();
            return new Reply(true);
        }

        var target = request.Click ?? request.Type ?? request.Select ?? request.Check ?? request.Uncheck;
        Stage = "finding the element";
        var element = Find(window, target, request.Name, request.ControlType)
            ?? throw new UiException($"no element {Describe(target, request.Name, request.ControlType)} in window '{Read(() => window.Name)}'");
        Stage = "acting on the element";
        if (request.Click is not null || (target is null && request.Type is null && request.Select is null && request.Check is null && request.Uncheck is null))
        {
            Click(element, window);
        }
        else if (request.Type is not null)
        {
            if (NativeEdit(element, request.Text ?? "") is { } edit)
            {
                // UI Automation's own way into a native edit box brings its window to the front; the box's own message
                // does not, and the app hears of the change (EN_CHANGE) as from a user.
                Detached(() => SendMessage(edit, SetText, IntPtr.Zero, request.Text ?? ""));
            }
            else if (element.Patterns.Value.PatternOrDefault is { } value)
            {
                Detached(() => value.SetValue(request.Text ?? ""));
            }
            else
            {
                // Without a value to set, the text is typed: only into the app, brought to the front for it.
                InFront(window, () =>
                {
                    element.Focus();
                    Keyboard.Type(request.Text ?? "");
                    return true;
                });
            }
        }
        else if (request.Select is not null)
        {
            var item = request.Item ?? throw new UiException("select needs an item");
            if (!Detached(() => SelectInNativeComboBox(element, item), notYet: true))
            {
                // Any other drop-down list closes when its window is not in front.
                Stage = "picking the item from the open list, with the app in front";
                InFront(window, () =>
                {
                    SelectItem(element, item, window);
                    return true;
                });
            }
        }
        else
        {
            var wanted = request.Check is not null ? ToggleState.On : ToggleState.Off;
            var toggle = element.Patterns.Toggle.PatternOrDefault ?? throw new UiException("the element cannot be checked or unchecked");
            // A toggle still running has opened a dialog; what happens next is up to the next step, so no more toggles.
            for (var attempt = 0; attempt < 3 && toggle.ToggleState.Value != wanted; attempt++)
            {
                if (!Detached(() => { toggle.Toggle(); return true; }, notYet: false))
                {
                    break;
                }
            }
        }

        return new Reply(true);
    }

    // An action whose handler opens a modal dialog does not return until the dialog closes. It runs apart and is waited
    // for a moment only: its failure is reported, and the tool then waits for the windows to settle, dialog included.
    private static void Detached(Action action) => Detached(() => { action(); return true; }, notYet: true);

    private static T Detached<T>(Func<T> action, T notYet)
    {
        var running = Task.Run(action);
        // Waiting on the handle does not throw: a failure is reported as itself, not wrapped.
        if (!((IAsyncResult)running).AsyncWaitHandle.WaitOne(TimeSpan.FromSeconds(2)))
        {
            return notYet;
        }

        return running.Exception is { } failed ? throw failed.InnerException ?? failed : running.Result;
    }

    // The window a step acts in: the one it names; otherwise a dialog the app has open, otherwise its main window.
    // Waits a moment for it, since a window a click opens may still be on its way.
    private AutomationElement Window(string? title)
    {
        var pattern = title is null ? null : new Regex(title);
        for (var attempt = 0; attempt < 20; attempt++)
        {
            // A dialog the app owns is a window inside its owner's, not one of its own on the desktop.
            var windows = Windows()
                .SelectMany(window => (Read(() => window.FindAllDescendants(_automation.ConditionFactory.ByControlType(ControlType.Window))) ?? []).Append(window))
                .Where(window => Read(() => window.Patterns.Window.PatternOrDefault) is not null).ToList();
            var found = pattern is not null
                ? windows.FirstOrDefault(window => pattern.IsMatch(Read(() => window.Name) ?? ""))
                : windows.FirstOrDefault(window => Read(() => window.Patterns.Window.PatternOrDefault?.IsModal.ValueOrDefault) == true)
                    ?? windows.FirstOrDefault(window => _main.IsMatch(Read(() => window.Name) ?? ""))
                    ?? windows.FirstOrDefault();
            if (found is not null)
            {
                return found;
            }

            Thread.Sleep(100);
        }

        throw new UiException(title is null ? "the app has no window open" : $"no window titled like '{title}'");
    }

    // In the step's window first, then in the app's other windows: a combo box's list or a menu can be a window of its own.
    private AutomationElement? Find(AutomationElement window, string? automationId, string? name, string? controlType) =>
        FindIn(window, automationId, name, controlType)
        ?? Windows().Where(other => !other.Equals(window)).Select(other => FindIn(other, automationId, name, controlType)).FirstOrDefault(found => found is not null);

    private AutomationElement? FindIn(AutomationElement window, string? automationId, string? name, string? controlType)
    {
        var conditions = _automation.ConditionFactory;
        FlaUI.Core.Conditions.ConditionBase? condition = null;
        if (!string.IsNullOrEmpty(automationId))
        {
            condition = conditions.ByAutomationId(automationId);
        }

        if (name is not null)
        {
            condition = condition is null ? conditions.ByName(name) : condition.And(conditions.ByName(name));
        }

        if (controlType is not null)
        {
            var type = Enum.TryParse<ControlType>(controlType, ignoreCase: true, out var parsed) ? parsed : throw new UiException($"no control type '{controlType}'");
            condition = condition is null ? conditions.ByControlType(type) : condition.And(conditions.ByControlType(type));
        }

        return condition is null ? null : Read(() => window.FindFirstDescendant(condition));
    }

    private static string Describe(string? automationId, string? name, string? controlType) =>
        string.Join(" ", new[] { automationId is null ? null : $"#{automationId}", name is null ? null : $"\"{name}\"", controlType }.OfType<string>());

    // Invoke where the control offers it, so that no mouse movement or screen position is involved; see Detached.
    private static void Click(AutomationElement element, AutomationElement window)
    {
        // A button with a window of its own (WinForms, Win32) gets the click as a posted message, which returns at
        // once: UI Automation's invoke runs the click inside the app and blocks it while a dialog it opens is up.
        var handle = Read(() => element.Properties.NativeWindowHandle.ValueOrDefault);
        if (handle != IntPtr.Zero && Read(() => element.Properties.ControlType.ValueOrDefault) == FlaUI.Core.Definitions.ControlType.Button)
        {
            // A button in a dialog box (a message box) ignores BM_CLICK while the box is not the active window, which
            // it is not with the front given back; its dialog hears of the click as WM_COMMAND BN_CLICKED instead.
            var parent = GetParent(handle);
            var parentType = new StringBuilder(16);
            GetClassName(parent, parentType, parentType.Capacity);
            if (parentType.ToString() == "#32770")
            {
                // As for a user, a disabled button does nothing.
                if (!IsWindowEnabled(handle))
                {
                    throw new UiException("the button is disabled");
                }

                PostMessage(parent, Command, new IntPtr(GetDlgCtrlID(handle) & 0xFFFF), handle);
            }
            else
            {
                PostMessage(handle, ButtonClick, IntPtr.Zero, IntPtr.Zero);
            }
        }
        else if (handle == IntPtr.Zero && Read(() => element.Properties.FrameworkId.ValueOrDefault) == "WinForm"
            && Read(() => element.Patterns.Invoke.PatternOrDefault) is not null && Strip(element) is { } strip)
        {
            // An item of a WinForms menu or tool bar has no window of its own, and its invoke blocks the app like a
            // button's. Its strip gets the click as posted mouse messages: no pointer moves, and the app handles them
            // in its own time.
            if (Read(() => element.Properties.IsEnabled.ValueOrDefault) == false)
            {
                throw new UiException("the item is disabled");
            }

            var point = PointIn(strip, Read(() => element.BoundingRectangle))
                ?? throw new UiException("the item is not shown on its menu or tool bar (scrolled away or in its overflow)");
            var where = new IntPtr((point.Y << 16) | (point.X & 0xFFFF));
            PostMessage(strip, MouseMove, IntPtr.Zero, where);
            PostMessage(strip, LeftButtonDown, new IntPtr(1), where);
            PostMessage(strip, LeftButtonUp, IntPtr.Zero, where);
            // A drop-down closes when the app loses the front, which it does right after a menu step: wait until the
            // drop-down has taken the click and closed.
            if ((GetWindowLong(strip, Style) & Popup) != 0)
            {
                for (var waited = 0; waited < 2000 && IsWindowVisible(strip); waited += 20)
                {
                    Thread.Sleep(20);
                }
            }
        }
        else if (element.Patterns.Invoke.PatternOrDefault is { } invoke)
        {
            Detached(invoke.Invoke);
        }
        else if (element.Patterns.Toggle.PatternOrDefault is { } toggle)
        {
            Detached(toggle.Toggle);
        }
        else if (element.Patterns.SelectionItem.PatternOrDefault is { } item)
        {
            Detached(item.Select);
        }
        else
        {
            // Only a mouse click is left: on the app, brought to the front for it.
            InFront(window, () =>
            {
                element.Click();
                return true;
            });
        }
    }

    // The window of the menu strip, drop-down or tool bar an item is drawn on; none for any other element.
    private static IntPtr? Strip(AutomationElement element)
    {
        var parent = Read(() => element.Parent);
        var type = parent is null ? default : Read(() => parent.Properties.ControlType.ValueOrDefault);
        return type is ControlType.MenuBar or ControlType.Menu or ControlType.ToolBar
            && Read(() => parent!.Properties.NativeWindowHandle.ValueOrDefault) is var handle && handle != IntPtr.Zero
                ? handle
                : null;
    }

    // The middle of an element as the strip's own client coordinates: UI Automation gives physical pixels, and the app
    // reads a mouse message in its own DPI awareness. Null when the middle is not inside the strip.
    private static Point? PointIn(IntPtr strip, System.Drawing.Rectangle box)
    {
        if (box.Width <= 0 || box.Height <= 0)
        {
            return null;
        }

        var point = new Point { X = box.Left + (box.Width / 2), Y = box.Top + (box.Height / 2) };
        var previous = SetThreadDpiAwarenessContext(GetWindowDpiAwarenessContext(strip));
        try
        {
            PhysicalToLogicalPointForPerMonitorDPI(strip, ref point);
            ScreenToClient(strip, ref point);
            return GetClientRect(strip, out var client) && point.X >= 0 && point.Y >= 0 && point.X < client.Right && point.Y < client.Bottom
                ? point
                : null;
        }
        finally
        {
            SetThreadDpiAwarenessContext(previous);
        }
    }

    private void SelectItem(AutomationElement element, string item, AutomationElement window)
    {
        var expand = element.Patterns.ExpandCollapse.PatternOrDefault;
        expand?.Expand();
        AutomationElement? found = null;
        for (var attempt = 0; attempt < 20 && found is null; attempt++)
        {
            Thread.Sleep(100);
            // The open list is inside the element, or a window of its own.
            found = Read(() => element.FindFirstDescendant(_automation.ConditionFactory.ByName(item)))
                ?? Windows().Select(window => Read(() => window.FindFirstDescendant(_automation.ConditionFactory.ByName(item).And(_automation.ConditionFactory.ByControlType(ControlType.ListItem)))))
                    .FirstOrDefault(candidate => candidate is not null);
        }

        if (found is null)
        {
            throw new UiException($"no item \"{item}\" in the element");
        }
        if (found.Patterns.SelectionItem.PatternOrDefault is { } selection)
        {
            Detached(selection.Select);
        }
        else
        {
            Click(found, window);
        }

        if (expand is not null && expand.ExpandCollapseState.ValueOrDefault == ExpandCollapseState.Expanded)
        {
            expand.Collapse();
        }
    }

    // "File>Save": each part is a menu item, opened in turn; the last one is clicked.
    private void OpenMenu(string path, AutomationElement window)
    {
        var parts = path.Split('>', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        AutomationElement scope = window;
        for (var index = 0; index < parts.Length; index++)
        {
            var condition = _automation.ConditionFactory.ByName(parts[index]).And(_automation.ConditionFactory.ByControlType(ControlType.MenuItem));
            // A drop-down menu can be a window of its own, and it takes a moment to open; look in all of the app's windows.
            AutomationElement? item = null;
            for (var attempt = 0; attempt < 20 && item is null; attempt++)
            {
                var current = scope;
                item = Read(() => current.FindFirstDescendant(condition))
                    ?? Windows().Select(candidate => Read(() => candidate.FindFirstDescendant(condition))).FirstOrDefault(found => found is not null);
                if (item is null)
                {
                    // A drop-down that was still closing when it was opened closes again: open it once more.
                    if (current.Patterns.ExpandCollapse.PatternOrDefault is { } parent
                        && Read(() => parent.ExpandCollapseState.ValueOrDefault) != ExpandCollapseState.Expanded)
                    {
                        Read(() => { parent.Expand(); return true; });
                    }

                    Thread.Sleep(100);
                }
            }

            if (item is null)
            {
                throw new UiException($"no menu item \"{parts[index]}\"");
            }
            if (index == parts.Length - 1)
            {
                Click(item, window);
            }
            else
            {
                if (item.Patterns.ExpandCollapse.PatternOrDefault is { } expand)
                {
                    // Left open by an earlier step, or still closing: start from closed.
                    if (Read(() => expand.ExpandCollapseState.ValueOrDefault) == ExpandCollapseState.Expanded)
                    {
                        expand.Collapse();
                        Thread.Sleep(150);
                    }

                    expand.Expand();
                }
                else
                {
                    Click(item, window);
                }

                Thread.Sleep(150);
                scope = item;
            }
        }
    }

    private static void PressKeys(string keys)
    {
        var parts = keys.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var codes = parts.Select(KeyCode).ToArray();
        if (codes.Length == 1)
        {
            Keyboard.Type(codes[0]);
        }
        else
        {
            Keyboard.TypeSimultaneously(codes);
        }
    }

    private static VirtualKeyShort KeyCode(string key) => key.ToUpperInvariant() switch
    {
        "CTRL" or "CONTROL" => VirtualKeyShort.CONTROL,
        "SHIFT" => VirtualKeyShort.SHIFT,
        "ALT" => VirtualKeyShort.ALT,
        "ENTER" or "RETURN" => VirtualKeyShort.RETURN,
        "ESC" or "ESCAPE" => VirtualKeyShort.ESCAPE,
        "TAB" => VirtualKeyShort.TAB,
        "SPACE" => VirtualKeyShort.SPACE,
        "DELETE" or "DEL" => VirtualKeyShort.DELETE,
        "BACKSPACE" => VirtualKeyShort.BACK,
        "UP" => VirtualKeyShort.UP,
        "DOWN" => VirtualKeyShort.DOWN,
        "LEFT" => VirtualKeyShort.LEFT,
        "RIGHT" => VirtualKeyShort.RIGHT,
        "HOME" => VirtualKeyShort.HOME,
        "END" => VirtualKeyShort.END,
        var single when single.Length == 1 && char.IsLetter(single[0]) => Enum.Parse<VirtualKeyShort>("KEY_" + single),
        var single when single.Length == 1 && char.IsDigit(single[0]) => Enum.Parse<VirtualKeyShort>("KEY_" + single),
        var function when function.StartsWith('F') && int.TryParse(function[1..], out var number) && number is >= 1 and <= 12 => Enum.Parse<VirtualKeyShort>(function),
        _ => throw new UiException($"no key '{key}'"),
    };

    private Reply CloseAll()
    {
        foreach (var window in Windows())
        {
            Read(() => { window.Patterns.Window.PatternOrDefault?.Close(); return true; });
        }

        return new Reply(true);
    }

    private const uint ButtonClick = 0x00F5;
    private const uint MouseMove = 0x0200;
    private const uint LeftButtonDown = 0x0201;
    private const uint LeftButtonUp = 0x0202;

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct Point
    {
        public int X;
        public int Y;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool ScreenToClient(IntPtr window, ref Point point);

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr window, out Rect rect);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr GetWindowDpiAwarenessContext(IntPtr window);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool PhysicalToLogicalPointForPerMonitorDPI(IntPtr window, ref Point point);

    private const uint NoSize = 0x0001;
    private const uint NoZOrder = 0x0004;
    private const uint NoActivate = 0x0010;

    private delegate bool WindowSeen(IntPtr window, IntPtr state);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool EnumWindows(WindowSeen seen, IntPtr state);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr window);

    private const uint Owner = 4;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr window, uint relation);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);

    private const uint ComboFindExact = 0x0158;
    private const uint ComboSetSelection = 0x014E;
    private const uint Command = 0x0111;
    private const int ComboSelectionChanged = 1;

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern IntPtr SendMessage(IntPtr window, uint message, IntPtr wParam, string lParam);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int GetDlgCtrlID(IntPtr window);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr GetParent(IntPtr window);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr window);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint attach, uint to, bool doAttach);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr window);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

    // UI Automation reads can fail while the app changes under them; a failed read is treated as no value.
    private static T? Read<T>(Func<T> read)
    {
        try
        {
            return read();
        }
        catch (Exception error) when (error is System.Runtime.InteropServices.COMException or FlaUI.Core.Exceptions.ElementNotAvailableException
            or FlaUI.Core.Exceptions.PropertyNotSupportedException or FlaUI.Core.Exceptions.PatternNotSupportedException or InvalidOperationException)
        {
            return default;
        }
    }
}

internal sealed class UiException(string message) : Exception(message);
