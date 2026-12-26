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
    private readonly string _kind;
    private bool _isDone;

    public IncomingCallWindow(string name, AvatarVisual avatar, bool video, string? groupName, IReadOnlyList<string> others)
    {
        InitializeComponent();
        NameText.Text = name;
        _kind = (groupName is null ? "is calling" : $"is calling {groupName}") + (video ? " with video" : string.Empty);
        ShowOthers(others);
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

    /// <summary>Who else is in the call or being rung.</summary>
    public void ShowOthers(IReadOnlyList<string> others) =>
        KindText.Text = _kind + (others.Count > 0 ? $"\nAlso called: {string.Join(", ", others)}" : string.Empty);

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
