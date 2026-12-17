using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace PaperTodo;

internal sealed class BackupProgressWindow : Window
{
    private readonly CancellationTokenSource _cancellation;
    private readonly TextBlock _stage;
    private readonly Button _cancel;
    private readonly string _cancelling;
    private bool _finished;
    private readonly Window? _owner;

    internal BackupProgressWindow(Window? owner, CancellationTokenSource cancellation,
        string title, string cancel, string cancelling)
        : this(owner, cancellation, title, cancel, cancelling, null) { }

    internal BackupProgressWindow(Window? owner, CancellationTokenSource cancellation,
        string title, string cancel, string cancelling, Style? buttonStyle)
    {
        _owner = PaperNoticeDialog.ResolveDialogOwner(owner);
        _cancellation = cancellation;
        _cancelling = cancelling;
        Title = title;
        Owner = _owner;
        Width = Math.Min(432, SystemParameters.WorkArea.Width - 32);
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = _owner == null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Foreground = Theme.TextBrush;
        FontFamily = AppTypography.UiFontFamily;
        Language = AppTypography.Language;
        AppTypography.ApplyTextRendering(this);
        var panel = new StackPanel();
        panel.Children.Add(new TextBlock
        {
            Text = title, Foreground = Theme.TextBrush, FontSize = AppTypography.Scale(16),
            FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 10)
        });
        _stage = new TextBlock { Foreground = Theme.WeakTextBrush, TextWrapping = TextWrapping.Wrap, FontSize = AppTypography.Scale(14), Margin = new Thickness(0, 0, 0, 12) };
        panel.Children.Add(_stage);
        var motion = new TranslateTransform();
        var indicator = new Border
        {
            Background = Theme.ActiveBrush, CornerRadius = new CornerRadius(3),
            HorizontalAlignment = HorizontalAlignment.Left, RenderTransform = motion
        };
        var track = new Border
        {
            Height = 6, Background = Theme.HoverBrush, Child = indicator,
            CornerRadius = new CornerRadius(3), Margin = new Thickness(0, 0, 0, 16)
        };
        track.SizeChanged += (_, _) =>
        {
            indicator.Width = track.ActualWidth / 3;
            if (AppController.Current?.State.EnableAnimations != false && SystemParameters.ClientAreaAnimation)
                motion.BeginAnimation(TranslateTransform.XProperty,
                    new DoubleAnimation(0, track.ActualWidth - indicator.Width, TimeSpan.FromSeconds(1))
                    {
                        AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever,
                        EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
                    });
            else indicator.HorizontalAlignment = HorizontalAlignment.Center;
        };
        track.Unloaded += (_, _) => motion.BeginAnimation(TranslateTransform.XProperty, null);
        panel.Children.Add(track);
        _cancel = new Button { Content = cancel, HorizontalAlignment = HorizontalAlignment.Right, Padding = new Thickness(16, 4, 16, 4), MinHeight = AppTypography.FitChrome(32) };
        if (buttonStyle != null) _cancel.Style = buttonStyle;
        _cancel.Click += (_, _) => RequestCancel();
        panel.Children.Add(_cancel);
        Content = PaperNoticeDialog.CreateCard(this, panel);
        if (_owner != null) _owner.Closed += OwnerClosed;
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            RequestCancel();
            e.Handled = true;
        }
        base.OnPreviewKeyDown(e);
    }

    internal void SetStage(string text)
    {
        if (!_finished && !_cancellation.IsCancellationRequested) _stage.Text = text;
    }

    private void OwnerClosed(object? sender, EventArgs e) => RequestCancel();

    private void RequestCancel()
    {
        if (_finished || _cancellation.IsCancellationRequested) return;
        _stage.Text = _cancelling;
        _cancel.IsEnabled = false;
        _cancel.Opacity = 0.55;
        _cancellation.Cancel();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_finished)
        {
            e.Cancel = true;
            RequestCancel();
        }
        base.OnClosing(e);
    }

    internal void Finish()
    {
        if (_finished) return;
        _finished = true;
        if (_owner != null) _owner.Closed -= OwnerClosed;
        if (IsVisible) Close();
    }
}
