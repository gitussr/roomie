using System.Windows;
using System.Windows.Controls;
using Roomie.Core.Profiles;

namespace Roomie.App.Views;

/// <summary>
/// The dot on a picture. Each status has its own shape as well as its own colour, for anyone who can't tell the colours
/// apart and for high contrast. Drawn by its style in Controls.xaml.
/// </summary>
public sealed class StatusDot : Control
{
    public static readonly DependencyProperty StatusProperty =
        DependencyProperty.Register(nameof(Status), typeof(PresenceStatus?), typeof(StatusDot), new PropertyMetadata(null));

    /// <summary>Null means not connected.</summary>
    public PresenceStatus? Status
    {
        get => (PresenceStatus?)GetValue(StatusProperty);
        set => SetValue(StatusProperty, value);
    }
}
