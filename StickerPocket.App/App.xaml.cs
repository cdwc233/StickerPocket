using StickerPocket.Core;
using Microsoft.UI.Xaml;

namespace StickerPocket;

public partial class App : Application
{
    public App()
    {
        InitializeComponent();
        Library = new LibraryStore(DataDirectory);
        Settings = AppSettings.Load(DataDirectory);
    }

    public string DataDirectory { get; } = AppPaths.ResolveDataDirectory();

    public LibraryStore Library { get; }

    public AppSettings Settings { get; }

    public MainWindow? MainWindow { get; private set; }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        MainWindow = new MainWindow();
        MainWindow.Activate();
    }
}
