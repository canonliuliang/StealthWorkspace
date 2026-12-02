using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;

namespace StealthWorkspace.Controls;

public sealed class BookmarkDestinationBox : ComboBox
{
    protected override AutomationPeer OnCreateAutomationPeer() => new DestinationPeer(this);

    private sealed class DestinationPeer(BookmarkDestinationBox box) : ComboBoxAutomationPeer(box)
    {
        private readonly DestinationValue _value = new(box);
        protected override object GetPatternCore(PatternInterface pattern) =>
            pattern == PatternInterface.Value ? _value : base.GetPatternCore(pattern);
    }

    // Return a separate provider. The built-in non-editable ComboBox value is
    // read-only, even when a derived ComboBoxAutomationPeer implements SetValue.
    private sealed class DestinationValue(BookmarkDestinationBox box) : FrameworkElementAutomationPeer(box), IValueProvider
    {
        public bool IsReadOnly => !box.IsEnabled;
        public string Value => (box.SelectedItem as BookmarkManager.Destination)?.AutomationId ?? "";
        public void SetValue(string value)
        {
            if (!box.IsEnabled || !box.IsLoaded) throw new InvalidOperationException();
            var destination = box.Items.OfType<BookmarkManager.Destination>().FirstOrDefault(d => d.AutomationId == value);
            box.SelectedItem = destination ?? throw new ArgumentException("Unknown bookmark destination.");
        }
    }

    public BookmarkDestinationBox()
    {
        SelectionChanged += (_, _) => AutomationProperties.SetItemStatus(this,
            (SelectedItem as BookmarkManager.Destination)?.AutomationId ?? "");
    }

    protected override void PrepareContainerForItemOverride(DependencyObject element, object item)
    {
        base.PrepareContainerForItemOverride(element, item);
        if (item is BookmarkManager.Destination folder)
        {
            AutomationProperties.SetAutomationId(element, folder.AutomationId);
            AutomationProperties.SetName(element, folder.Name);
        }
    }

    protected override void ClearContainerForItemOverride(DependencyObject element, object item)
    {
        element.ClearValue(AutomationProperties.AutomationIdProperty);
        element.ClearValue(AutomationProperties.NameProperty);
        base.ClearContainerForItemOverride(element, item);
    }
}
