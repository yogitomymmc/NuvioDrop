using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using NuvioDrop.Windows;

namespace NuvioDrop.Desktop;

// Edge drops own their batch. The normal Send page's selection is untouched.
internal sealed class EdgeSendWindow
{
    private readonly Window window=new(){Title="NuvioDrop · Send to phone"};
    private readonly TextBlock heading=new(){Text="Finding your phone",FontSize=28,TextWrapping=TextWrapping.Wrap,FontWeight=Microsoft.UI.Text.FontWeights.SemiBold};
    private readonly TextBlock detail=new(){TextWrapping=TextWrapping.Wrap,Foreground=new SolidColorBrush(ColorHelper.FromArgb(255,176,184,199))};
    private readonly ListView phones=new(){DisplayMemberPath="Name",MaxHeight=150,MinHeight=70,SelectionMode=ListViewSelectionMode.Single};
    private readonly ProgressRing activity=new(){IsActive=true,Width=28,Height=28,HorizontalAlignment=HorizontalAlignment.Left,Foreground=new SolidColorBrush(ColorHelper.FromArgb(255,19,188,244))};
    private readonly Button send=new(){Content="Send files",IsEnabled=false,Style=(Style)Application.Current.Resources["NuvioPrimary"]};
    private readonly TaskCompletionSource closed=new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource stop;
    private readonly CancellationToken token;
    private readonly Receiver receiver;
    private readonly string[] paths;
    private readonly Action<string> notify;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer timer;
    private ReadyPhone[] listed=[];
    private bool requiresChoice,preparing,ended;
    private OutboundTransfer? batch;
    private Task preparation=Task.CompletedTask;
    private string? failure;
    private readonly long opened=Environment.TickCount64;

    private EdgeSendWindow(Receiver receiver,string[] paths,Action<string> notify,CancellationToken cancel)
    {
        this.receiver=receiver;this.paths=paths;this.notify=notify;
        stop=CancellationTokenSource.CreateLinkedTokenSource(cancel);token=stop.Token;
        var title=new Grid{Height=40,Margin=new Thickness(18,0,10,0)};
        var titleText=new TextBlock{Text="NuvioDrop",FontWeight=Microsoft.UI.Text.FontWeights.SemiBold,VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(0,0,45,0)};title.Children.Add(titleText);
        var close=new Button{Content="\uE8BB",FontFamily=new FontFamily("Segoe MDL2 Assets"),FontSize=11,HorizontalAlignment=HorizontalAlignment.Right,Background=new SolidColorBrush(Colors.Transparent),BorderThickness=new Thickness(0)};
        close.Click+=(_,_)=>window.Close();title.Children.Add(close);
        var body=new StackPanel{Spacing=17,Margin=new Thickness(28,18,28,26)};
        body.Children.Add(heading);
        body.Children.Add(new TextBlock{Text=paths.Length==1?Path.GetFileName(paths[0]):$"{paths.Length} files",FontSize=17,TextTrimming=TextTrimming.CharacterEllipsis,MaxLines=1});
        body.Children.Add(detail);body.Children.Add(activity);body.Children.Add(phones);
        var actions=new StackPanel{Orientation=Orientation.Horizontal,Spacing=10};
        var cancelButton=new Button{Content="Cancel",Style=(Style)Application.Current.Resources["NuvioButton"]};
        cancelButton.Click+=(_,_)=>window.Close();actions.Children.Add(send);actions.Children.Add(cancelButton);body.Children.Add(actions);
        body.Children.Add(new TextBlock{Text="The original files stay on this PC.",FontSize=12,Foreground=new SolidColorBrush(ColorHelper.FromArgb(255,128,140,159))});
        var grid=new Grid{RequestedTheme=ElementTheme.Dark,Background=new SolidColorBrush(ColorHelper.FromArgb(255,23,26,33))};
        grid.RowDefinitions.Add(new RowDefinition{Height=new GridLength(40)});grid.RowDefinitions.Add(new RowDefinition{Height=new GridLength(1,GridUnitType.Star)});
        var scroll=new ScrollViewer{Content=body,VerticalScrollBarVisibility=ScrollBarVisibility.Auto};Grid.SetRow(scroll,1);grid.Children.Add(title);grid.Children.Add(scroll);
        window.Content=grid;
        if(window.AppWindow.Presenter is OverlappedPresenter presenter) {presenter.SetBorderAndTitleBar(true,false);presenter.IsResizable=false;presenter.IsMaximizable=false;presenter.IsMinimizable=false;}
        window.ExtendsContentIntoTitleBar=true;window.SetTitleBar(titleText);
        window.AppWindow.Resize(new global::Windows.Graphics.SizeInt32(460,520));
        var pointer=System.Windows.Forms.Cursor.Position;
        var area=DisplayArea.GetFromPoint(new global::Windows.Graphics.PointInt32(pointer.X,pointer.Y),DisplayAreaFallback.Primary).WorkArea;
        window.AppWindow.Move(new global::Windows.Graphics.PointInt32(area.X+24,area.Y+Math.Max(12,(area.Height-520)/2)));
        phones.SelectionChanged+=(_,_)=>send.IsEnabled=!preparing && phones.SelectedItem is ReadyPhone;
        send.Click+=(_,_)=>{if(phones.SelectedItem is ReadyPhone phone) preparation=Prepare(phone);};
        timer=window.DispatcherQueue.CreateTimer();timer.Interval=TimeSpan.FromMilliseconds(400);timer.Tick+=(_,_)=>Refresh();
        window.Closed+=(_,_)=>{
            ended=true;timer.Stop();stop.Cancel();
            if(batch is {Accepted:false}) batch.Stop.Cancel();
            closed.TrySetResult();
        };
    }
    internal static async Task Send(Receiver receiver,string[] paths,Action<string> notify,CancellationToken cancel)
    {
        if(cancel.IsCancellationRequested) return;
        var view=new EdgeSendWindow(receiver,paths,notify,cancel);
        using var registration=cancel.Register(()=>view.window.DispatcherQueue.TryEnqueue(()=>{if(!view.ended) view.window.Close();}));
        try
        {
            if(cancel.IsCancellationRequested) {view.window.Close();return;}
            view.window.Activate();view.timer.Start();view.Refresh();
            await view.closed.Task;
            await view.preparation;
        }
        finally {view.stop.Dispose();}
    }
    private void Refresh()
    {
        if(ended) return;
        if(batch!=null)
        {
            if(batch.Accepted) {window.Close();return;}
            if(!batch.Running) {notify("The transfer was declined, cancelled or timed out.");window.Close();}
            return;
        }
        if(preparing) return;
        if(Environment.TickCount64-opened>120_000) {notify("No phone was selected. Drop the files again when your phone is ready.");window.Close();return;}
        var available=receiver.Outgoing.Phones();
        var automatic=EdgeDropPolicy.AutoPhone(available,ref requiresChoice);
        if(!available.Select(p=>(p.Id,p.Name)).SequenceEqual(listed.Select(p=>(p.Id,p.Name))))
        {
            string? selected=(phones.SelectedItem as ReadyPhone)?.Id;
            listed=available;phones.ItemsSource=listed;
            phones.SelectedItem=listed.FirstOrDefault(p=>p.Id==selected);
        }
        activity.Visibility=available.Length==0 && failure==null?Visibility.Visible:Visibility.Collapsed;
        phones.Visibility=available.Length==0?Visibility.Collapsed:Visibility.Visible;
        send.Visibility=requiresChoice?Visibility.Visible:Visibility.Collapsed;
        heading.Text=failure!=null?"Couldn't send files":available.Length==0?"Finding your phone":"Choose your phone";
        detail.Text=failure ?? (available.Length==0?"On your iPhone or Android, open Receive files, choose this PC and tap Ready to receive. Use the same local network.":"Select the phone that should receive these files.");
        if(automatic!=null) preparation=Prepare(automatic);
    }
    private async Task Prepare(ReadyPhone phone)
    {
        if(preparing || ended || token.IsCancellationRequested) return;
        failure=null;preparing=true;send.IsEnabled=false;send.Visibility=phones.Visibility=Visibility.Collapsed;activity.Visibility=Visibility.Visible;
        heading.Text="Preparing files";detail.Text=phone.Name;
        try
        {
            var files=await Outbox.Prepare(paths,token);
            token.ThrowIfCancellationRequested();
            receiver.Outgoing.Offer(phone,files);batch=receiver.Outgoing.Current;
            heading.Text="Waiting for your phone";detail.Text=$"Accept the transfer on {phone.Name}.";
        }
        catch(OperationCanceledException) { }
        catch(Exception error) when(error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            requiresChoice=true;
            failure=error.Message;
            if(!ended) {heading.Text="Couldn't send files";detail.Text=error.Message;activity.Visibility=Visibility.Collapsed;send.Visibility=phones.Visibility=Visibility.Visible;send.IsEnabled=phones.SelectedItem is ReadyPhone;}
            notify(error.Message);
            // Hold the error until an explicit retry while refreshing recipients.
        }
        finally {preparing=false;}
    }
}
