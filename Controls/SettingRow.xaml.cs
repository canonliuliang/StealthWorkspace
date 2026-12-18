using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace StealthWorkspace.Controls;

public sealed partial class SettingRow : UserControl
{
    public SettingRow()
    {
        InitializeComponent();
        SizeChanged += (_, args) => ArrangeEditor(WorkspaceTypography.Available(args.NewSize.Width));
    }

    public string Title { get => Label.Text; set => Label.Text = value; }
    public string Description
    {
        get => Hint.Text;
        set
        {
            Hint.Text = value;
            Hint.Visibility = string.IsNullOrEmpty(value) ? Visibility.Collapsed : Visibility.Visible;
        }
    }
    public string Glyph { get => Icon.Glyph; set => Icon.Glyph = value; }
    public string Keywords { get; set; } = "";
    public bool Frequent { get; set; }
    internal string Warning
    {
        set
        {
            WarningText.Text = value;
            WarningText.Visibility = string.IsNullOrEmpty(value) ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    public Control? Editor
    {
        get => EditorHost.Child as Control;
        set
        {
            EditorHost.Child = value;
            if (value is ComboBox or ToggleSwitch)
            {
                AutomationProperties.SetLabeledBy(value, Label);
                AutomationProperties.GetDescribedBy(value).Add(Hint);
            }
        }
    }

    internal void ShowDivider(bool visible) =>
        Layout.BorderThickness = new Thickness(0, visible ? 1 : 0, 0, 0);

    private void ArrangeEditor(double width)
    {
        if (width <= 0) return;
        bool stacked = Editor switch
        {
            ComboBox => width < 536,
            Button => width < 460,
            ToggleSwitch => width < 304,
            _ => false
        };
        Grid.SetColumnSpan(Copy, stacked || Editor == null ? 2 : 1);
        Grid.SetRow(EditorHost, stacked ? 1 : 0);
        Grid.SetColumn(EditorHost, stacked ? 1 : 2);
        Grid.SetColumnSpan(EditorHost, stacked ? 2 : 1);
        Layout.RowSpacing = stacked ? 8 : 0;
        if (Editor is ComboBox) EditorHost.Width = stacked ? double.NaN : 236;
    }
}
