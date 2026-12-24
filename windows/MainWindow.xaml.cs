using System;
using System.IO;
using System.Text.Json;
using System.Windows;
using Microsoft.Win32;

namespace NuvioDrop.Windows;

public partial class MainWindow : Window
{
    readonly FolderSettings settings;
    internal MainWindow(FolderSettings settings)
    {
        this.settings = settings;
        InitializeComponent();
        try { Folder.Text = settings.Read() ?? "Папка ещё не выбрана"; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        { Folder.Text = "Не удалось прочитать настройки. Выберите папку заново."; }
    }

    void Minimize(object sender, RoutedEventArgs e) => Hide();
    void ToggleSize(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    void ExitWindow(object sender, RoutedEventArgs e) => Close();

    void Demo(object sender, RoutedEventArgs e) => ((App)Application.Current).StartDemo();

    void Details(object sender, RoutedEventArgs e)
    {
        var dns = PlatformCheck.HasDnsSd() ? "доступен" : "недоступен";
        MessageBox.Show(this, $"В этой версии можно выбрать папку для будущих передач. Путь сохранится на этом компьютере. Для подключения откройте меню значка N в трее и выберите «Включить приём».\n\n.NET {Environment.Version} · WPF\nAPI DNS-SD {dns}", "О NuvioDrop", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    void PickFolder(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Папка для файлов" };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            settings.Save(dialog.FolderName);
            Folder.Text = dialog.FolderName;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { MessageBox.Show(this, ex.Message, "Не удалось сохранить папку", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }
}

