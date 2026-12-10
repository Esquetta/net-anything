namespace NetAnything.Tests;

/// <summary>A test that needs a Windows desktop session; skipped elsewhere.</summary>
public sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute()
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip = "Desktop apps are driven through Windows UI Automation.";
        }
    }
}

/// <summary>A Windows-only theory; see <see cref="WindowsFactAttribute"/>.</summary>
public sealed class WindowsTheoryAttribute : TheoryAttribute
{
    public WindowsTheoryAttribute()
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip = "Desktop apps are driven through Windows UI Automation.";
        }
    }
}

/// <summary>A desktop app is driven through its windows; each action's result is the window tree that follows it.</summary>
[Collection("desktop")]
public class DesktopTests
{
    private static string App(string runtime) =>
        Path.Combine(AppContext.BaseDirectory, "fixture-desktop", runtime, "NetAnything.FixtureDesktop.exe").Replace("\\", "/");

    private const string Steps = """
        [
          { "id": "type-mug", "type": "NameBox", "text": "Mug" },
          { "id": "add-mug", "click": "AddButton" },
          { "id": "type-lamp", "type": "NameBox", "text": "Lamp" },
          { "id": "count", "type": "CountBox", "text": "3" },
          { "id": "add-lamp", "click": "AddButton" },
          { "id": "gift", "check": "GiftCheck" },
          { "id": "size", "select": "SizeBox", "item": "Large" },
          { "id": "save", "menu": "File>Save" },
          { "id": "clear", "click": "ClearButton" },
          { "id": "confirm", "name": "Yes", "controlType": "Button", "window": "Confirm" },
          { "id": "type-cup", "type": "NameBox", "text": "Cup" },
          { "id": "add-cup", "click": "AddButton" }
        ]
        """;

    private static TargetRepo DesktopRepo(string steps = Steps, string? extra = null)
    {
        var repo = new TargetRepo();
        repo.Write(".netanything/config.json", $$"""
            {
              "kind": "desktop",
              "start": { "command": "{{App("net8.0-windows")}}" },
              "startAfter": { "command": "{{App("net10.0-windows")}}" },
              "readyWindow": "^Shop$",
              "files": ["out/"],
              "stepTimeoutSeconds": 20{{extra}}
            }
            """);
        repo.Write(".netanything/requests.json", steps);
        repo.Commit("a desktop app");
        return repo;
    }

    [WindowsFact]
    public async Task A_desktop_app_is_recorded_action_by_action_and_its_upgrade_passes_the_gate()
    {
        using var repo = DesktopRepo();
        var (recordExit, recordOutput) = await repo.Run("", "record");
        Assert.True(recordExit == 0, recordOutput);
        var recording = repo.Read(".netanything/recording.json");
        repo.Commit("record behaviour");

        // The gate starts the .NET 10 build of the same app.
        var (exitCode, output) = await repo.Run("", "gate");

        Assert.True(exitCode == 0, output);
        Assert.Contains("12/12 steps match", output);
        // (start) and (end) are not steps, for record as for the gate.
        Assert.Contains("Recorded 12 steps", recordOutput);
        Assert.Contains("listitem \\\"Mug x1\\\"", recording);
        Assert.Contains("listitem \\\"Lamp x3\\\"", recording);
        Assert.Contains("checkbox #GiftCheck \\\"Gift wrap\\\" [checked]", recording);
        Assert.Contains("value=\\\"Large\\\"", recording);
        Assert.Contains("file: out/order.txt: gift: yes", recording);
        // The question the app asks is a window of its own, and what it does when closed with unsaved work is a step.
        Assert.Contains("window \\\"Confirm\\\"", recording);
        Assert.Contains("\"(end)\"", recording);
        Assert.Contains("Unsaved changes", recording);
        // The clock in the status bar is scrubbed.
        Assert.Contains("Opened <DATETIME-12H>", recording);
        Assert.False(Directory.Exists(Path.Combine(repo.Path, "out")));
    }

    [WindowsFact]
    public async Task A_slow_window_of_another_app_does_not_slow_the_steps()
    {
        // A window of another app that is slow to answer (a game, an app that hangs) held up every step when the tool
        // listed the desktop's windows through UI Automation, which asks each of them: these two steps took 90 seconds.
        var start = new System.Diagnostics.ProcessStartInfo(App("net8.0-windows")) { UseShellExecute = false };
        start.ArgumentList.Add("bystander");
        using var bystander = System.Diagnostics.Process.Start(start)!;
        try
        {
            bystander.WaitForInputIdle();
            using var repo = DesktopRepo("""
                [
                  { "id": "type-mug", "type": "NameBox", "text": "Mug" },
                  { "id": "add-mug", "click": "AddButton" }
                ]
                """);
            var watch = System.Diagnostics.Stopwatch.StartNew();

            var (exitCode, output) = await repo.Run("", "record");

            Assert.True(exitCode == 0, output);
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(45), $"record took {watch.Elapsed.TotalSeconds:0} seconds");
        }
        finally
        {
            bystander.Kill();
            bystander.WaitForExit();
        }
    }

    [WindowsTheory]
    [InlineData("desk-list", "add-mug", "listitem \"Mug (1)\"")]
    [InlineData("desk-file", "save", "+file: out/order.txt: gift: maybe")]
    [InlineData("desk-disabled", "gift", "[disabled]")]
    [InlineData("desk-close", "(end)", "-")]
    public async Task Gate_fails_and_names_the_step_when_the_app_behaves_differently(string variant, string step, string expectedText)
    {
        using var repo = DesktopRepo();
        await repo.RecordAndCommit();

        var (exitCode, output) = await repo.Run(variant, "gate");

        Assert.Equal(1, exitCode);
        Assert.Contains($"=== {step}", output);
        Assert.Contains(expectedText, output);
    }

    [WindowsFact]
    public async Task An_element_that_is_not_there_fails_the_step()
    {
        using var repo = DesktopRepo("""[ { "id": "missing", "click": "NoSuchButton" } ]""");

        var (exitCode, output) = await repo.Run("", "record");

        Assert.Equal(1, exitCode);
        Assert.Contains("missing: no element #NoSuchButton", output);
    }

    [WindowsFact]
    public async Task A_relative_command_is_found_from_its_working_directory()
    {
        using var repo = new TargetRepo();
        var folder = Path.Combine(AppContext.BaseDirectory, "fixture-desktop").Replace("\\", "/");
        repo.Write(".netanything/config.json", $$"""
            {
              "kind": "desktop",
              "start": { "command": "net8.0-windows/NetAnything.FixtureDesktop.exe", "workingDirectory": "{{folder}}" },
              "readyWindow": "^Shop$",
              "files": ["out/"],
              "stepTimeoutSeconds": 20
            }
            """);
        repo.Write(".netanything/requests.json", """[ { "id": "type-mug", "type": "NameBox", "text": "Mug" } ]""");
        repo.Commit("a desktop app started by a relative path");

        var (exitCode, output) = await repo.Run("", "record");

        Assert.True(exitCode == 0, output);
        Assert.Contains("value=\\\"Mug\\\"", repo.Read(".netanything/recording.json"));
    }

    private static TargetRepo ToolsRepo(string steps)
    {
        var repo = new TargetRepo();
        repo.Write(".netanything/config.json", $$"""
            {
              "kind": "desktop",
              "start": { "command": "{{App("net8.0-windows")}}", "args": ["tools"] },
              "readyWindow": "^Tools$",
              "stepTimeoutSeconds": 20
            }
            """);
        repo.Write(".netanything/requests.json", steps);
        repo.Commit("the tools window of a desktop app");
        return repo;
    }

    [WindowsFact]
    public async Task A_grid_a_tool_bar_dialog_and_a_dialog_of_a_hidden_owner_are_read_the_same_on_every_run()
    {
        // Seen on a real WinForms app (LogExpert): the cells of a grid have ids larger than an int that change on
        // every run; a tool bar button that opens a dialog held the app inside UI Automation until the step timed out;
        // a dialog owned by a window that is not shown was not seen at all.
        using var repo = ToolsRepo("""
            [
              { "id": "find", "name": "Find", "controlType": "Button" },
              { "id": "find-text", "type": "FindBox", "text": "Lamp", "window": "^Find$" },
              { "id": "find-ok", "click": "FindOk", "window": "^Find$" },
              { "id": "notice", "click": "NoticeButton" },
              { "id": "notice-ok", "click": "NoticeOk", "window": "^Notice$" }
            ]
            """);

        var (exitCode, output) = await repo.Run("", "record");

        Assert.True(exitCode == 0, output);
        var recording = repo.Read(".netanything/recording.json");
        Assert.Contains("value=\\\"Lamp\\\"", recording);
        Assert.Contains("Found Lamp", recording);
        Assert.Matches("dataitem [^\\n]*value=\\\\\"Mug\\\\\"", recording);
        Assert.Contains("window \\\"Notice\\\"", recording);
        Assert.Contains("Notice read", recording);
    }

    [WindowsFact]
    public async Task A_menu_item_that_opens_a_dialog_does_not_hold_up_the_app()
    {
        using var repo = ToolsRepo("""
            [
              { "id": "find", "menu": "Edit>Find..." },
              { "id": "find-text", "type": "FindBox", "text": "Cup", "window": "^Find$" },
              { "id": "find-ok", "click": "FindOk", "window": "^Find$" }
            ]
            """);

        var (exitCode, output) = await repo.Run("", "record");

        Assert.True(exitCode == 0, output);
        Assert.Contains("Found Cup", repo.Read(".netanything/recording.json"));
    }

    [Theory]
    [InlineData("""[ { "id": "a", "click": "A", "key": "Enter" } ]""", "one action")]
    [InlineData("""[ { "id": "a", "type": "NameBox" } ]""", "type needs a text")]
    [InlineData("""[ { "id": "a", "click": "A", "args": ["x"] } ]""", "nothing else")]
    [InlineData("""[ { "id": "a", "click": "A", "window": "[" } ]""", "not a valid regular expression")]
    public async Task Record_refuses_a_desktop_step_of_the_wrong_shape(string steps, string named)
    {
        using var repo = DesktopRepo(steps);

        var (exitCode, output) = await repo.Run("", "record");

        Assert.Equal(1, exitCode);
        Assert.Contains(named, output);
    }
}

/// <summary>Desktop tests take the foreground; they run one at a time.</summary>
[CollectionDefinition("desktop", DisableParallelization = true)]
public sealed class DesktopCollection;
