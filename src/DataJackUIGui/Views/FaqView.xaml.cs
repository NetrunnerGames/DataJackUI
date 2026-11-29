using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using DataJackUIGui.ViewModels;

namespace DataJackUIGui.Views;

public partial class FaqView : UserControl
{
    private readonly DispatcherTimer _seekTimer;
    private MediaElement? _activePlayer;
    private Slider? _activeSlider;
    private TextBlock? _activeTimeText;
    private bool _isDraggingSeek;

    public FaqView(FaqViewModel vm)
    {
        DataContext = vm;
        InitializeComponent();

        _seekTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _seekTimer.Tick += SeekTimer_Tick;
        Unloaded += (_, _) => _seekTimer.Stop();
    }

    private void SeekTimer_Tick(object? sender, EventArgs e)
    {
        if (_activePlayer is null || _activeSlider is null || _isDraggingSeek) return;
        if (!_activePlayer.NaturalDuration.HasTimeSpan) return;

        var total = _activePlayer.NaturalDuration.TimeSpan;
        var pos = _activePlayer.Position;
        _activeSlider.Maximum = total.TotalSeconds;
        _activeSlider.Value = pos.TotalSeconds;

        if (_activeTimeText is not null)
        {
            _activeTimeText.Text = $"{pos:mm\\:ss} / {total:mm\\:ss}";
        }
    }

    private void FaqVideoPlayer_MediaOpened(object sender, RoutedEventArgs e)
    {
        if (sender is not MediaElement player) return;
        _activePlayer = player;
        var parent = VisualTreeHelper.GetParent(VisualTreeHelper.GetParent(player));
        _activeSlider = FindChild<Slider>(parent, "FaqVideoSeekSlider");
        _activeTimeText = FindChild<TextBlock>(parent, "FaqVideoTimeText");

        if (player.NaturalDuration.HasTimeSpan && _activeSlider is not null)
        {
            var total = player.NaturalDuration.TimeSpan;
            _activeSlider.Maximum = total.TotalSeconds;
            if (_activeTimeText is not null)
                _activeTimeText.Text = $"00:00 / {total:mm\\:ss}";
        }
        _seekTimer.Start();
    }

    private void SeekSlider_PreviewMouseDown(object sender, MouseButtonEventArgs e) => _isDraggingSeek = true;

    private void SeekSlider_PreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        _isDraggingSeek = false;
        if (sender is Slider slider && slider.Tag is MediaElement player)
        {
            player.Position = TimeSpan.FromSeconds(slider.Value);
        }
    }

    private async void PlayVideo_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: MediaElement player, DataContext: FaqItem item }) return;
        if (string.IsNullOrWhiteSpace(item.VideoUrl)) return;

        if (player.Source is null)
        {
            string localPath = Path.Combine(Path.GetTempPath(), "DataJackUI-Tutorial.mp4");
            if (!File.Exists(localPath) || new FileInfo(localPath).Length == 0)
            {
                try
                {
                    using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
                    http.DefaultRequestHeaders.Add("User-Agent", AppConfig.DefaultUserAgent);
                    byte[] bytes = await http.GetByteArrayAsync(item.VideoUrl);
                    await File.WriteAllBytesAsync(localPath, bytes);
                }
                catch
                {
                    player.Source = new Uri(item.VideoUrl, UriKind.Absolute);
                    player.Play();
                    return;
                }
            }
            player.Source = new Uri(localPath, UriKind.Absolute);
        }

        _activePlayer = player;
        player.Play();
        _seekTimer.Start();
    }

    private void PauseVideo_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: MediaElement player })
        {
            player.Pause();
        }
    }

    private void RestartVideo_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: MediaElement player })
        {
            player.Position = TimeSpan.Zero;
            player.Play();
            _seekTimer.Start();
        }
    }

    private static T? FindChild<T>(DependencyObject? parent, string name) where T : FrameworkElement
    {
        if (parent is null) return null;
        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T typed && typed.Name == name) return typed;
            var found = FindChild<T>(child, name);
            if (found is not null) return found;
        }
        return null;
    }
}
