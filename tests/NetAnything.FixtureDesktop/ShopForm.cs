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
        Application.Run(args is ["bystander"] ? new Bystander() : new ShopForm());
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
