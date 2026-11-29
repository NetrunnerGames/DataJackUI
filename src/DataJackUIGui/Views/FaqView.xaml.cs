using System.Windows;
using System.Windows.Controls;
using DataJackUIGui.ViewModels;

namespace DataJackUIGui.Views;

public partial class FaqView : UserControl
{
    public FaqView(FaqViewModel vm)
    {
        DataContext = vm;
        InitializeComponent();
    }

    private void PlayVideo_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: MediaElement player })
        {
            player.Play();
        }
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
        }
    }
}
