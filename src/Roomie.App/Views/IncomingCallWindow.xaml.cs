using System.ComponentModel;
using System.Windows;
using Roomie.App.Services;

namespace Roomie.App.Views;

/// <summary>
/// Asks whether to answer, in the corner of the screen and above other windows. It never takes the keyboard, so a key
/// being typed elsewhere can't answer a call.
/// </summary>
public partial class IncomingCallWindow : Window
{
    private const double Gap = 16;
    private bool _isDone;

    public IncomingCallWindow(string name, AvatarVisual avatar, bool video)
    {
        InitializeComponent();
        NameText.Text = name;
        KindText.Text = video ? "is calling with video" : "is calling";
        Avatar.Avatar = avatar;
        SizeChanged += (_, _) =>
        {
            var area = SystemParameters.WorkArea;
            Left = area.Right - ActualWidth - Gap;
            Top = area.Bottom - ActualHeight - Gap;
        };
    }

    /// <summary>With whether this person wants their camera on.</summary>
    public event EventHandler<bool>? Answered;

    public event EventHandler? Declined;

    /// <summary>The call no longer needs an answer.</summary>
    public void Dismiss()
    {
        if (!_isDone)
        {
            _isDone = true;
            Close();
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);

        // Closed with the keyboard, for example.
        if (!_isDone)
        {
            _isDone = true;
            Declined?.Invoke(this, EventArgs.Empty);
        }
    }

    private void OnVideo(object sender, RoutedEventArgs e) => Answer(video: true);

    private void OnVoice(object sender, RoutedEventArgs e) => Answer(video: false);

    private void OnDecline(object sender, RoutedEventArgs e) => Close();

    private void Answer(bool video)
    {
        Dismiss();
        Answered?.Invoke(this, video);
    }
}
