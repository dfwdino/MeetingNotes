using System.Windows;
using System.Windows.Controls;

namespace MeetingNotes.Views;

public partial class StepBar : System.Windows.Controls.UserControl
{
    public static readonly DependencyProperty StepProperty = DependencyProperty.Register(
        nameof(Step), typeof(int), typeof(StepBar),
        new PropertyMetadata(0, (d, _) => ((StepBar)d).Refresh()));

    /// <summary>The current stage: 0 record, 1 process, 2 review. Earlier stages stay lit.</summary>
    public int Step
    {
        get => (int)GetValue(StepProperty);
        set => SetValue(StepProperty, value);
    }

    public StepBar()
    {
        InitializeComponent();
        Refresh();
    }

    private void Refresh()
    {
        (Border line, TextBlock label)[] stages = [(Line0, Label0), (Line1, Label1), (Line2, Label2)];
        foreach (var (index, (line, label)) in stages.Index())
        {
            var reached = index <= Step;
            line.SetResourceReference(Border.BackgroundProperty, reached ? "AccentBrush" : "SeparatorBrush");
            label.SetResourceReference(TextBlock.ForegroundProperty,
                reached ? "TextPrimaryBrush" : "TextMutedBrush");
        }
    }
}
