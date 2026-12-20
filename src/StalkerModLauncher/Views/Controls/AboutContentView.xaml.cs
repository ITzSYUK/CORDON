using System.Windows;
using System.Windows.Controls;

namespace StalkerModLauncher.Views.Controls;

public partial class AboutContentView : UserControl
{
    public static readonly DependencyProperty UseCardLayoutProperty = DependencyProperty.Register(
        nameof(UseCardLayout),
        typeof(bool),
        typeof(AboutContentView),
        new PropertyMetadata(false));

    public AboutContentView()
    {
        InitializeComponent();
    }

    public bool UseCardLayout
    {
        get => (bool)GetValue(UseCardLayoutProperty);
        set => SetValue(UseCardLayoutProperty, value);
    }
}
