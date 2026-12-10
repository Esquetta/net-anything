using System.Globalization;

namespace Shop.Desktop;

/// <summary>
/// A small order form: text boxes, a button, a list, a check box, a combo box, a menu, a confirmation dialog, a
/// clock in the status bar, a file it saves, and a question when it is closed with unsaved changes.
/// NETANYTHING_FIXTURE_VARIANT plants the wrong behaviours the gate must catch.
/// </summary>
internal sealed class ShopForm : Form
{
    private static readonly string Variant = Environment.GetEnvironmentVariable("NETANYTHING_FIXTURE_VARIANT") ?? "";

    private readonly TextBox _name = new() { Name = "NameBox", AccessibleName = "Item name", Left = 10, Top = 40, Width = 160 };
    private readonly TextBox _count = new() { Name = "CountBox", AccessibleName = "Count", Left = 180, Top = 40, Width = 50, Text = "1" };
    private readonly Button _add = new() { Name = "AddButton", Text = "Add", Left = 240, Top = 38 };
    private readonly ListBox _items = new() { Name = "ItemList", AccessibleName = "Items", Left = 10, Top = 70, Width = 300, Height = 100 };
    private readonly CheckBox _gift = new() { Name = "GiftCheck", Text = "Gift wrap", Left = 10, Top = 180, Enabled = Variant != "desk-disabled" };
    private readonly ComboBox _size = new() { Name = "SizeBox", AccessibleName = "Size", Left = 120, Top = 180, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly Button _clear = new() { Name = "ClearButton", Text = "Clear", Left = 240, Top = 178 };
    private readonly Label _status = new() { Name = "StatusLabel", Text = "Ready", Left = 10, Top = 215, Width = 300 };
    private readonly Label _clock = new() { Name = "ClockLabel", Left = 10, Top = 240, Width = 300 };
    private bool _saved = true;

    public ShopForm()
    {
        Text = "Shop";
        Width = 360;
        Height = 330;
        _size.Items.AddRange(["Small", "Large"]);
        _size.SelectedIndex = 0;
        _clock.Text = "Opened " + DateTime.Now.ToString("M/d/yyyy h:mm:ss tt", CultureInfo.InvariantCulture);

        var menu = new MenuStrip { Name = "MainMenu" };
        var file = new ToolStripMenuItem("File");
        file.DropDownItems.Add(new ToolStripMenuItem("Save", null, (_, _) => Save()));
        file.DropDownItems.Add(new ToolStripMenuItem("Exit", null, (_, _) => Close()));
        menu.Items.Add(file);
        MainMenuStrip = menu;

        _add.Click += (_, _) => Add();
        _clear.Click += (_, _) =>
        {
            if (MessageBox.Show(this, "Clear all items?", "Confirm", MessageBoxButtons.YesNo) == DialogResult.Yes)
            {
                _items.Items.Clear();
                _status.Text = "Cleared";
            }
        };
        _gift.CheckedChanged += (_, _) => _status.Text = _gift.Checked ? "Will be gift wrapped" : "No gift wrap";
        _size.SelectedIndexChanged += (_, _) => _status.Text = $"Size {_size.SelectedItem}";
        FormClosing += (_, closing) =>
        {
            if (!_saved && Variant != "desk-close"
                && MessageBox.Show(this, "Save changes before closing?", "Unsaved changes", MessageBoxButtons.YesNo) == DialogResult.Yes)
            {
                Save();
            }
        };

        Controls.AddRange([menu, _name, _count, _add, _items, _gift, _size, _clear, _status, _clock]);
    }

    private void Add()
    {
        var count = int.TryParse(_count.Text, out var parsed) ? parsed : 0;
        _items.Items.Add(Variant == "desk-list" ? $"{_name.Text} ({count})" : $"{_name.Text} x{count}");
        _status.Text = $"Added {_items.Items.Count} item{(_items.Items.Count == 1 ? "" : "s")}";
        _name.Text = "";
        _saved = false;
    }

    private void Save()
    {
        Directory.CreateDirectory("out");
        var lines = _items.Items.Cast<string>().Append(Variant == "desk-file" ? "gift: maybe" : $"gift: {(_gift.Checked ? "yes" : "no")}");
        File.WriteAllLines(Path.Combine("out", "order.txt"), lines);
        _status.Text = "Saved";
        _saved = true;
    }

    [STAThread]
    private static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        Application.Run(args switch { ["bystander"] => new Bystander(), ["tools"] => new ToolsForm(), _ => new ShopForm() });
    }
}

/// <summary>
/// The window of some other app on the same desktop, one that is slow: asked for its UI Automation provider, which is
/// what any reading of it through UI Automation starts with, it takes three seconds to answer.
/// </summary>
internal sealed class Bystander : Form
{
    private const int GetObject = 0x003D;

    public Bystander()
    {
        Text = "Bystander";
        Width = 240;
        Height = 120;
    }

    protected override bool ShowWithoutActivation => true;

    protected override void WndProc(ref Message message)
    {
        if (message.Msg == GetObject)
        {
            Thread.Sleep(3000);
        }

        base.WndProc(ref message);
    }
}

/// <summary>
/// Controls that WinForms draws without windows of their own: a tool bar and a menu whose items open a modal dialog,
/// and a grid. Also a dialog whose owner is a hidden window.
/// </summary>
internal sealed class ToolsForm : Form
{
    private readonly Label _found = new() { Name = "FoundLabel", Text = "Nothing found", Left = 10, Top = 200, Width = 300 };

    public ToolsForm()
    {
        Text = "Tools";
        Width = 360;
        Height = 300;

        var menu = new MenuStrip { Name = "MainMenu" };
        var edit = new ToolStripMenuItem("Edit");
        edit.DropDownItems.Add(new ToolStripMenuItem("Find...", null, (_, _) => Find()));
        menu.Items.Add(edit);
        MainMenuStrip = menu;

        var tools = new ToolStrip { Name = "ToolBar", Dock = DockStyle.None, Top = 28, Left = 0 };
        tools.Items.Add(new ToolStripButton("Find", null, (_, _) => Find()) { DisplayStyle = ToolStripItemDisplayStyle.Text });

        var grid = new DataGridView
        {
            Name = "Grid", Left = 10, Top = 60, Width = 320, Height = 100,
            AllowUserToAddRows = false, RowHeadersVisible = false, ReadOnly = true,
        };
        grid.Columns.Add("Item", "Item");
        grid.Columns.Add("Count", "Count");
        grid.Rows.Add("Mug", "1");
        grid.Rows.Add("Lamp", "3");
        grid.Rows.Add("Cup", "2");

        var notice = new Button { Name = "NoticeButton", Text = "Notice", Left = 10, Top = 170 };
        notice.Click += (_, _) =>
        {
            // WinForms makes the window that is active the owner of a dialog shown without one; with this app behind
            // another, that can be a window of its own that is not shown.
            using var hidden = new Form();
            _ = hidden.Handle;
            using var dialog = new Form { Text = "Notice", Width = 200, Height = 120, ShowInTaskbar = false };
            var ok = new Button { Name = "NoticeOk", Text = "OK", DialogResult = DialogResult.OK, Left = 10, Top = 10 };
            dialog.Controls.Add(ok);
            dialog.AcceptButton = ok;
            dialog.ShowDialog(hidden);
            _found.Text = "Notice read";
        };

        Controls.AddRange([menu, tools, grid, notice, _found]);
    }

    private void Find()
    {
        using var dialog = new Form { Text = "Find", Width = 260, Height = 140, ShowInTaskbar = false };
        var text = new TextBox { Name = "FindBox", Left = 10, Top = 10, Width = 200 };
        var ok = new Button { Name = "FindOk", Text = "OK", DialogResult = DialogResult.OK, Left = 10, Top = 40 };
        var cancel = new Button { Name = "FindCancel", Text = "Cancel", DialogResult = DialogResult.Cancel, Left = 100, Top = 40 };
        dialog.Controls.AddRange([text, ok, cancel]);
        if (dialog.ShowDialog(this) == DialogResult.OK)
        {
            _found.Text = $"Found {text.Text}";
        }
    }
}
