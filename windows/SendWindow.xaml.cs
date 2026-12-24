using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;

namespace NuvioDrop.Windows;

public partial class SendWindow : Window
{
    private readonly Outbox outbox;
    private readonly ObservableCollection<FileInfo> selected = new();
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private ReadyPhone[] listed = [];
    private CancellationTokenSource? preparation;
    private OutboundTransfer? transfer;
    private bool closed;

    internal SendWindow(Outbox outbox)
    {
        this.outbox = outbox;
        InitializeComponent();
        Files.ItemsSource = selected;
        Files.SelectionChanged += (_, _) => Remove.IsEnabled = Files.SelectedItem != null;
        timer.Tick += (_, _) => Refresh();
        timer.Start();
        Closed += (_, _) =>
        {
            closed = true;
            timer.Stop();
            CancelPending();
        };
        ShowSelection();
    }

    internal void TransferStarted(OutboundTransfer batch)
    {
        if (closed) return;
        transfer = batch;
        Hide();
    }

    private void Refresh()
    {
        if (transfer is { Running: false } finished)
        {
            foreach (var sent in finished.Files.Take(finished.Next))
            {
                var match = selected.FirstOrDefault(file => file.FullName == sent.Path);
                if (match != null) selected.Remove(match);
            }
            Status.Text = finished.Done ? $"Files sent: {finished.Next}" : $"Transfer stopped. Files sent: {finished.Next}";
            transfer = null;
            ShowSelection();
        }
        if (ChooseDevice.Visibility != Visibility.Visible) return;
        var online = outbox.Phones();
        if (online.Select(phone => (phone.Id, phone.Name)).SequenceEqual(listed.Select(phone => (phone.Id, phone.Name)))) return;
        string? previous = (Phones.SelectedItem as ReadyPhone)?.Id;
        listed = online;
        Phones.ItemsSource = listed;
        Phones.SelectedItem = listed.FirstOrDefault(phone => phone.Id == previous);
        if (Phones.SelectedItem == null && listed.Length == 1) Phones.SelectedIndex = 0;
        Status.Text = listed.Length == 0 ? "Waiting for a paired phone…" : "";
    }

    private void ShowSelection()
    {
        ShowOnly(Selection);
        FileCount.Text = selected.Count == 1 ? "1 file selected" : $"{selected.Count} files selected";
        long bytes = 0;
        foreach (var file in selected)
        {
            try { if (file.Exists) bytes += file.Length; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        FileSize.Text = selected.Count == 0 ? "Select files to transfer." : $"{bytes / 1048576d:F1} MB";
        Files.Visibility = selected.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        Remove.IsEnabled = Files.SelectedItem != null;
        Choose.IsEnabled = selected.Count > 0;
    }

    private void ShowOnly(FrameworkElement visible)
    {
        Selection.Visibility = visible == Selection ? Visibility.Visible : Visibility.Collapsed;
        ChooseDevice.Visibility = visible == ChooseDevice ? Visibility.Visible : Visibility.Collapsed;
        Waiting.Visibility = visible == Waiting ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SelectFiles(object sender, RoutedEventArgs args)
    {
        var picker = new OpenFileDialog { Multiselect = true, CheckFileExists = true, Title = "Select files" };
        if (picker.ShowDialog(this) != true) return;
        foreach (string path in picker.FileNames)
        {
            if (selected.Count >= 500) { Status.Text = "Select up to 500 files."; break; }
            if (selected.All(file => !string.Equals(file.FullName, path, StringComparison.OrdinalIgnoreCase)))
                selected.Add(new FileInfo(path));
        }
        ShowSelection();
    }

    private void RemoveFile(object sender, RoutedEventArgs args)
    {
        if (Files.SelectedItem is FileInfo file) selected.Remove(file);
        ShowSelection();
    }

    private void ChoosePhone(object sender, RoutedEventArgs args)
    {
        ShowOnly(ChooseDevice);
        Send.IsEnabled = false;
        Status.Text = "Waiting for a paired phone…";
        listed = [];
        Phones.ItemsSource = listed;
        Refresh();
    }

    private void PhoneChanged(object sender, SelectionChangedEventArgs args)
    {
        Send.IsEnabled = Phones.SelectedItem is ReadyPhone;
    }

    private async void SendFiles(object sender, RoutedEventArgs args)
    {
        if (Phones.SelectedItem is not ReadyPhone phone || preparation != null) return;
        using var task = new CancellationTokenSource();
        preparation = task;
        string[] paths = selected.Select(file => file.FullName).ToArray();
        Status.Text = "";
        WaitingTitle.Text = "Preparing files…";
        WaitingDetail.Text = phone.Name;
        ShowOnly(Waiting);
        try
        {
            var files = await Outbox.Prepare(paths, task.Token);
            task.Token.ThrowIfCancellationRequested();
            if (closed) return;
            outbox.Offer(phone, files);
            transfer = outbox.Current;
            WaitingTitle.Text = "Waiting for approval";
            WaitingDetail.Text = $"Accept the transfer on {phone.Name}.";
        }
        catch (OperationCanceledException) { if (!closed) ShowSelection(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (!closed) { Status.Text = error.Message; ShowSelection(); }
        }
        finally { preparation = null; }
    }

    private void Back(object sender, RoutedEventArgs args) { Status.Text = ""; ShowSelection(); }
    private void CloseWindow(object sender, RoutedEventArgs args) => Close();
    private void Cancel(object sender, RoutedEventArgs args) { CancelPending(); ShowSelection(); }
    private void CancelPending()
    {
        preparation?.Cancel();
        if (transfer is { Running: true } active) active.Stop.Cancel();
    }

    private void DragHeader(object sender, MouseButtonEventArgs args)
    {
        if (args.ButtonState == MouseButtonState.Pressed) DragMove();
    }
}
