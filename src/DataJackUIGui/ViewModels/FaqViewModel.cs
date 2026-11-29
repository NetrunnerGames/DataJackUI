using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace DataJackUIGui.ViewModels;

public partial class FaqItem : ObservableObject
{
    [ObservableProperty]
    private string _category = "";

    [ObservableProperty]
    private string _question = "";

    [ObservableProperty]
    private string _answer = "";

    [ObservableProperty]
    private string? _videoUrl;
}

public partial class FaqViewModel : ObservableObject
{
    [ObservableProperty]
    private ObservableCollection<FaqItem> _items = [];

    public FaqViewModel()
    {
        Items = new ObservableCollection<FaqItem>
        {
            new()
            {
                Category = "Tutorial",
                Question = "How do I use DataJackUI?",
                Answer = "Watch the walkthrough video below:",
                VideoUrl = "https://files.catbox.moe/bsljqt.mp4"
            }
        };
    }
}
