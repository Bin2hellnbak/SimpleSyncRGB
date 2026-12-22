using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

using Windows.Graphics;
using Windows.UI;
using WinRT.Interop;

namespace SimpleSyncRGB;

public partial class App : Application
{
    readonly Mutex instance = new(false,@"Local\SimpleSyncRGB.Lighting");
    Window window = null!;
    Tray tray = null!;
    Engine bridge=null!;
    readonly CancellationTokenSource cancel=new();
    Task running=Task.CompletedTask;
    readonly TextBlock status=Hint("");
    readonly TextBlock summary=Hint("");
    readonly Border swatch=new(){Width=20,Height=20,CornerRadius=new(10)};
    readonly DispatcherTimer timer=new(){Interval=TimeSpan.FromSeconds(2)};
    public App() => InitializeComponent();

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        if(Environment.GetCommandLineArgs() is [_, "--aura-worker"]) {
            AuraDriver.RunWorker();
            Exit();
            return;
        }
        if (SignIn.HandleHelper(Environment.GetCommandLineArgs())) { Exit(); return; }
        if (!instance.WaitOne(0)) { if (!Environment.GetCommandLineArgs().Contains("--startup")) Tray.Wake(); Exit(); return; }
        var local=Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var legacy=Path.Combine(local,"DeskLink");
        bool startup=Environment.GetCommandLineArgs().Contains("--startup");
        bridge=new Engine(Path.Combine(local,"SimpleSyncRGB"),legacy,startup);
        if(startup) _=ReleaseStandalone();
        window = new Window {Title="SimpleSyncRGB", SystemBackdrop=new MicaBackdrop()};
        window.AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory,"SimpleSyncRGB.ico"));
        window.AppWindow.Closing += (_,e) => { if(!quitting) { e.Cancel=true; Hide(); } };
        var dispatcher=window.DispatcherQueue;
        tray = new Tray(WindowNative.GetWindowHandle(window),RequestShow,()=>dispatcher.TryEnqueue(Quit),
            bridge.DevicesChanged,bridge.PowerChanged,bridge.SessionChanged,
            ()=>TrayPower.For(bridge.Current()),action=>dispatcher.TryEnqueue(()=>ApplyTrayPower(action)));
        bridge.Changed+=()=>dispatcher.TryEnqueue(()=>{if(!quitting && window.Content!=null) Refresh();});
        running=Task.Run(async ()=>{
            await bridge.Start();
            await new Server(bridge).Run(cancel.Token);
        });
        timer.Tick+=(_,_)=>Refresh();
        if(!startup) RequestShow();
        if(Update.Installed) _=WatchUpdates(cancel.Token);
    }

    async void ApplyTrayPower(TrayPower action)
    {
        if(quitting) return;
        try {
            int code=await Task.Run(()=>bridge.Manual(action.Body,vendorsOnly:false));
            if(!quitting) status.Text=code==204?"":"Some devices are reconnecting. Check their status below.";
        } catch {if(!quitting) status.Text="Could not change lighting power. Check your lighting systems.";}
    }

    async Task ReleaseStandalone()
    {
        // Give an independent DeskLink sign-in task a chance to start. Only
        // a running bridge with sharing enabled needs the offline-replay wait.
        await Task.Delay(2500);
        try {
            if(EventWaitHandle.TryOpenExisting(Server.BridgeName,out var handle)) {
                handle.Dispose();
                return;
            }
        } catch {}
        bridge.Ready();
    }

    Update? availableUpdate;
    TextBlock? updateText;
    Button? updateButton;
    bool updating;
    string updateStatus="";

    void ShowUpdateStatus(string message)
    {
        updateStatus=message;
        if(updateText!=null) updateText.Text=message;
        if(updateButton!=null){
            updateButton.IsEnabled=!updating;
            updateButton.Content=availableUpdate==null?"Check for updates":"Install update";
        }
    }

    async Task WatchUpdates(CancellationToken token)
    {
        try {
            await Task.Delay(TimeSpan.FromSeconds(30),token);
            await Task.Run(Update.Clean,token);
            while(!token.IsCancellationRequested){
                if(Update.Automatic && !updating) await CheckUpdates(token);
                await Task.Delay(TimeSpan.FromHours(24),token);
            }
        } catch(OperationCanceledException) {}
    }

    async Task CheckUpdates(CancellationToken token)
    {
        updating=true;
        ShowUpdateStatus("Checking GitHub…");
        try {
            availableUpdate=await Update.Check(token);
            updateStatus=availableUpdate is {} next?$"SimpleSyncRGB {next.Version} is available.":"You're up to date.";
        } catch {updateStatus="Couldn’t check for updates. Try again later.";}
        finally {updating=false;if(!quitting) ShowUpdateStatus(updateStatus);}
    }

    async void UpdateClick(object sender,RoutedEventArgs args)
    {
        if(updating || quitting) return;
        if(availableUpdate is not {} next){await CheckUpdates(cancel.Token);return;}
        updating=true;
        ShowUpdateStatus(updateStatus);
        try {
            var prompt=new ContentDialog {XamlRoot=window.Content.XamlRoot,
                Title=$"Install SimpleSyncRGB {next.Version}?",
                Content=$"Download the {next.Size/1048576.0:F1} MB installer and any changed components? SimpleSyncRGB will briefly release lighting control and restart in the tray. Your settings will stay in place.",
                PrimaryButtonText="Install and restart",CloseButtonText="Not now",DefaultButton=ContentDialogButton.Close};
            if(await prompt.ShowAsync()!=ContentDialogResult.Primary || quitting) return;
            ShowUpdateStatus("Downloading and verifying the installer…");
            await next.Install(()=>!quitting,cancel.Token);
        } catch {updateStatus="Update couldn’t finish. Try again later.";}
        finally {updating=false;if(!quitting) ShowUpdateStatus(updateStatus);}
    }

    bool quitting;
    async void Quit()
    {
        if(quitting) return;
        quitting=true;
        timer.Stop();
        editTimer.Stop();
        tray.Dispose();
        cancel.Cancel();
        try {
            await running.WaitAsync(TimeSpan.FromSeconds(2));
        } catch {}
        try {await bridge.Close().WaitAsync(TimeSpan.FromSeconds(4));} catch {}
        Exit();
    }
    // WinUI initialization can pump another tray click before Content is set.
    // Queue once and hold the guard through construction and activation.
    bool opening;
    void RequestShow()
    {
        if(quitting || opening) return;
        opening=true;
        try {
            if(!window.DispatcherQueue.TryEnqueue(()=>{
                try {if(!quitting) Show();}
                catch(Exception ex) {ReportOpenFailure(ex);}
                finally {opening=false;}
            })) opening=false;
        }
        catch(Exception ex) {opening=false;ReportOpenFailure(ex);}
    }

    static void ReportOpenFailure(Exception ex)
    {
        try {
            var folder=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"SimpleSyncRGB");
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder,"window-error.log"),$"{DateTimeOffset.Now:u} {ex.GetType().Name} 0x{ex.HResult:X8} {ex.StackTrace}");
        } catch { }
    }

    void Show()
    {
        if (window.Content==null)
        {
            window.Content=Panel();
            double scale=Tray.GetDpiForWindow(WindowNative.GetWindowHandle(window))/96.0;
            window.AppWindow.Resize(new SizeInt32((int)(584*scale),(int)(800*scale)));
        }
        Refresh();
        timer.Start();
        window.AppWindow.Show();
        window.Activate();
    }

    void Hide() { timer.Stop(); window.AppWindow.Hide(); }

    readonly List<(VendorLight light,TextBlock label)> rgbRows=new();

    void Refresh()
    {
        if(window.Content==null) return;
        updateEditor?.Invoke();
        foreach(var update in sections) update();
        foreach(var row in rgbRows) row.label.Text=row.light.Status;
        try
        {
            swatch.Visibility=bridge.DynamicEnabled ? Visibility.Visible : Visibility.Collapsed;
            if(!bridge.DynamicEnabled) {summary.Text="Off · Leave Windows settings unchanged";return;}
            var s=Lighting.Read();
            summary.Text=$"{(s.Enabled?"On":"Off")}  ·  {s.Level}%  ·  {(s.Accent?"Accent":$"#{s.R:X2}{s.G:X2}{s.B:X2}")}";
            swatch.Background=new SolidColorBrush(Color.FromArgb(255,(byte)s.R,(byte)s.G,(byte)s.B));
        }
        catch { summary.Text="Settings unavailable"; }
    }
    readonly List<Action> sections=new();

    static TextBlock Hint(string text)=>new() {Text=text,FontSize=13,Opacity=.75,TextWrapping=TextWrapping.Wrap};

    static Grid Line(UIElement labels,FrameworkElement control)
    {
        var grid=new Grid {ColumnSpacing=14,Padding=new Thickness(4,6,4,6)};
        grid.ColumnDefinitions.Add(new());
        grid.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
        grid.Children.Add(labels);
        Grid.SetColumn(control,1);
        control.VerticalAlignment=VerticalAlignment.Center;
        grid.Children.Add(control);
        return grid;
    }

    static StackPanel Labels(string name,string? detail=null)
    {
        var labels=new StackPanel {VerticalAlignment=VerticalAlignment.Center,Spacing=2};
        labels.Children.Add(new TextBlock {Text=name,FontSize=15,TextWrapping=TextWrapping.Wrap});
        if(detail!=null) labels.Children.Add(Hint(detail));
        return labels;
    }
    ToggleSwitch Option(StackPanel group,string name,string? detail,Func<bool> read,Func<bool,Task> change)
    {
        var control=new ToggleSwitch {IsOn=read(),HorizontalAlignment=HorizontalAlignment.Right};
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(control,name);
        control.Toggled+=async (_,_)=>{
            if(!control.IsEnabled || control.IsOn==read()) return;
            control.IsEnabled=false;
            try {await change(control.IsOn);}
            catch {status.Text=$"Could not save {name}.";}
            finally {control.IsOn=read();control.IsEnabled=true;Refresh();}
        };
        group.Children.Add(Line(Labels(name,detail),control));
        return control;
    }

    void AddSetupHelp(StackPanel group,VendorLight light)
    {
        bool aura=light==bridge.Aura;
        var help=new StackPanel {Spacing=5,Margin=new Thickness(16,0,12,6)};
        var text=Hint("");
        help.Children.Add(text);
        var (title,url)=light==bridge.Corsair
            ? ("Get iCUE","https://www.corsair.com/us/en/s/icue")
            : aura ? ("Get Armoury Crate","https://www.asus.com/supportonly/armoury%20crate/helpdesk_download/")
            : ("Get Razer Synapse","https://www.razer.com/synapse-4");
        var link=new HyperlinkButton {Content=title,NavigateUri=new Uri(url),Padding=new Thickness(0)};
        var install=new Button {Content="Set up direct ASUS lighting"};
        help.Children.Add(link);
        help.Children.Add(install);
        group.Children.Add(help);
        bool installing=false,serviceDetected=false;
        string? feedback=null;
        void Render()
        {
            if(!light.Enabled){help.Visibility=Visibility.Collapsed;return;}
            bool missing=light.Devices?.Items.Length==0;
            if(aura && !serviceDetected) serviceDetected=Update.HasAuraService;
            bool needsService=aura && !serviceDetected;
            if(!missing && !needsService && !installing){help.Visibility=Visibility.Collapsed;return;}
            help.Visibility=Visibility.Visible;
            bool hasSdk=aura && Update.HasAuraSdk;
            bool canInstall=needsService && hasSdk && Update.Installed;
            install.Visibility=canInstall?Visibility.Visible:Visibility.Collapsed;
            link.Visibility=hasSdk?Visibility.Collapsed:Visibility.Visible;
            text.Text=feedback ?? (light==bridge.Corsair
                ? "Keep iCUE running, allow SimpleSyncRGB when prompted and turn off Device Memory Mode."
                : !aura ? "Keep Chroma Apps enabled in Synapse and allow SimpleSyncRGB."
                : canInstall ? "For smooth fades, waves and individual devices, add the optional ASUS lighting service."
                : !hasSdk ? "Install or update Armoury Crate with Aura Sync, then reopen SimpleSyncRGB."
                : "Choose a colour to connect your ASUS devices.");
        }
        install.Click+=async (_,_)=>{
            if(installing || updating || quitting) return;
            installing=true;
            install.IsEnabled=false;
            try {
                var prompt=new ContentDialog{XamlRoot=window.Content.XamlRoot,Title="Set up direct ASUS lighting?",
                    Content="SimpleSyncRGB will download and verify the 2 MB DeskLink Aura service. Windows will ask for administrator approval. The service runs in the background and controls ASUS lighting for this account.",
                    PrimaryButtonText="Install service",CloseButtonText="Not now",DefaultButton=ContentDialogButton.Close};
                if(await prompt.ShowAsync()!=ContentDialogResult.Primary || quitting) return;
                feedback="Downloading and verifying ASUS lighting support…";
                Render();
                await Update.InstallAura(cancel.Token);
                feedback=null;
                if(!quitting && light.State?.Controlled==true) await Task.Run(light.Rescan);
            } catch(System.ComponentModel.Win32Exception ex) when(ex.NativeErrorCode==1223) {
                feedback="Setup cancelled. You can try again whenever you’re ready.";
            } catch {feedback="Couldn’t finish ASUS setup. Check your connection and try again.";}
            finally {
                installing=false;
                if(!quitting){install.IsEnabled=true;Render();Refresh();}
            }
        };
        sections.Add(Render);
    }

    UIElement Panel()
    {

        var stack=new StackPanel {Spacing=10,Margin=new Thickness(24,18,24,26)};
        stack.Children.Add(new TextBlock {Text="SimpleSyncRGB",Style=(Style)Resources["TitleTextBlockStyle"]});
        bool NoSystems()=>!bridge.DynamicEnabled && !bridge.Corsair.Enabled && !bridge.Razer.Enabled && !bridge.Aura.Enabled;
        bool firstChoice=NoSystems();
        var welcome=Labels("Choose your lighting systems",
            "Turn on the brands you use, then choose a colour or effect. Your other lights stay as they are.");
        stack.Children.Add(welcome);
        sections.Add(()=>welcome.Visibility=NoSystems()
            ? Visibility.Visible : Visibility.Collapsed);
        var editor=Editor();
        var accentPanel=new StackPanel();
        var follow=Option(accentPanel,"Follow Windows accent colour",
            "Use the current accent now and whenever it changes. Lights that are off stay off.",
            ()=>bridge.FollowAccent,async value=>{await Task.Run(()=>bridge.SetFollowAccent(value));});
        sections.Add(()=>{
            if(follow.IsEnabled && follow.IsOn!=bridge.FollowAccent) follow.IsOn=bridge.FollowAccent;
        });
        if(!firstChoice){stack.Children.Add(editor);stack.Children.Add(accentPanel);stack.Children.Add(status);}
        var systemsTitle=new TextBlock {Text="Lighting systems",FontSize=18,FontWeight=Microsoft.UI.Text.FontWeights.SemiBold};
        stack.Children.Add(systemsTitle);
        sections.Add(()=>systemsTitle.Visibility=welcome.Visibility==Visibility.Visible?Visibility.Collapsed:Visibility.Visible);
        var lighting=new StackPanel {Spacing=5};
        var row=new StackPanel {Orientation=Orientation.Horizontal,Spacing=12,VerticalAlignment=VerticalAlignment.Center};
        swatch.VerticalAlignment=VerticalAlignment.Center;
        row.Children.Add(swatch);
        var windowsLabels=new StackPanel();
        var link=new HyperlinkButton {Content="Windows Dynamic Lighting",FontSize=15,Padding=new Thickness(0)};
        link.Click+=async (_,_)=>await Windows.System.Launcher.LaunchUriAsync(new Uri("ms-settings:personalization-lighting"));
        windowsLabels.Children.Add(link);
        windowsLabels.Children.Add(summary);
        row.Children.Add(windowsLabels);
        var settings=new ToggleSwitch {IsOn=bridge.DynamicEnabled,HorizontalAlignment=HorizontalAlignment.Right};
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(settings,"Windows Dynamic Lighting");
        settings.Toggled+=async (_,_)=>{
            if(settings.IsOn==bridge.DynamicEnabled) return;
            settings.IsEnabled=false;
            try {await bridge.EnableDynamic(settings.IsOn);Refresh();}
            catch {settings.IsOn=bridge.DynamicEnabled;status.Text="Could not save lighting settings.";}
            finally {settings.IsEnabled=true;}
        };
        var card=new Grid {Padding=new Thickness(12,6,12,6), CornerRadius=new(8),
            Background=(Brush)Resources["CardBackgroundFillColorDefaultBrush"]};
        card.ColumnDefinitions.Add(new()); card.ColumnDefinitions.Add(new(){Width=GridLength.Auto}); Grid.SetColumn(settings,1); card.Children.Add(row);
        card.Children.Add(settings);
        lighting.Children.Add(card);
        void AddLighting(string name,VendorLight light)
        {
            var control=new ToggleSwitch {IsOn=light.Enabled,HorizontalAlignment=HorizontalAlignment.Right};
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(control,name);
            var item=new Grid {Padding=new Thickness(12,6,12,6),CornerRadius=new(8),Background=card.Background};
            item.ColumnDefinitions.Add(new());
            item.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
            var labels=new StackPanel {VerticalAlignment=VerticalAlignment.Center};
            labels.Children.Add(new TextBlock {Text=name,FontSize=15});
            var hint=new TextBlock {Text=light.Status,FontSize=14,Opacity=.9,TextWrapping=TextWrapping.Wrap};
            rgbRows.Add((light,hint));
            labels.Children.Add(hint);
            item.Children.Add(labels);
            Grid.SetColumn(control,1);
            item.Children.Add(control);
            control.Toggled+=async (_,_)=>{
                if(control.IsOn==light.Enabled) return;
                control.IsEnabled=false;
                try {
                    bool value=control.IsOn;
                    await Task.Run(()=>bridge.SetVendor(light,value));
                    Refresh();
                }
                catch {control.IsOn=light.Enabled;status.Text="Could not save lighting settings.";}
                finally {control.IsEnabled=true;}
            };
            lighting.Children.Add(item);
            if(light.Devices is not { } devices) return;
            AddSetupHelp(lighting,light);
            var list=new StackPanel {Spacing=6};
            var picker=new Expander {Content=list,HorizontalAlignment=HorizontalAlignment.Stretch,
                HorizontalContentAlignment=HorizontalAlignment.Stretch,Margin=new Thickness(12,0,0,4)};
            string? signature=null;
            void UpdateList()
            {
                picker.Visibility=light.Enabled?Visibility.Visible:Visibility.Collapsed;
                if(!light.Enabled) return;
                var items=devices.Items;
                var next=light.State?.Controlled+"|"+string.Join("|",items.Select(d=>d.Key+devices.Enabled(d)+devices.Conflict(d)+d.Detail));
                if(next==signature) return;
                signature=next;
                list.Children.Clear();
                picker.Header=items.Length==0?"Devices":$"Devices · {items.Count(devices.Enabled)} of {items.Length} selected";
                if(items.Length==0) {
                    list.Children.Add(Hint(light==bridge.Aura
                        ? "Choose a colour to discover devices. Individual controls need the Aura service."
                        : "Choose a colour to connect and discover devices."));
                }
                if(light.State?.Controlled==true) {
                    var rescan=new Button {Content="Refresh devices"};
                    rescan.Click+=async (_,_)=>{
                        rescan.IsEnabled=false;
                        try {await Task.Run(light.Rescan);}
                        catch {status.Text="Could not refresh lighting devices.";}
                        finally {rescan.IsEnabled=true;Refresh();}
                    };
                    list.Children.Add(rescan);
                }
                foreach(var d in items) {
                    if(devices.Conflict(d) is string reason) list.Children.Add(Labels(d.Name,reason));
                    else Option(list,d.Name,d.Detail,()=>devices.Enabled(d),
                        on=>Task.Run(()=>light.SelectDevice(d,on)));
                }
            }
            sections.Add(UpdateList);
            UpdateList();
            lighting.Children.Add(picker);
        }
        AddLighting("Corsair iCUE",bridge.Corsair);
        AddLighting("Razer Chroma",bridge.Razer);
        AddLighting("ASUS Aura",bridge.Aura);

        stack.Children.Add(lighting);
        if(firstChoice){stack.Children.Add(editor);stack.Children.Add(accentPanel);stack.Children.Add(status);}
        var connect=new StackPanel {Margin=new Thickness(0,8,0,0)};
        var startup=new ComboBox {Width=165};
        startup.Items.Add("Off");
        startup.Items.Add("Standard");
        startup.Items.Add("High priority");
        var help=new TextBlock {Text="Start silently with Windows. High priority uses Task Scheduler.",
            TextWrapping=TextWrapping.Wrap,FontSize=14,Opacity=.9};
        StartMode active;
        try {active=SignIn.Current();}
        catch {active=StartMode.Off;help.Text="Windows startup status unavailable.";}
        startup.SelectedIndex=(int)active;
        startup.SelectionChanged+=async (_,_)=>{
            var selected=(StartMode)startup.SelectedIndex;
            if(selected==active || !startup.IsEnabled) return;
            startup.IsEnabled=false;
            try
            {
                await Task.Run(()=>SignIn.Apply(selected,active));
                active=selected;
                help.Text=active switch {
                    StartMode.Early=>"High priority startup is enabled. SimpleSyncRGB runs with normal permissions.",
                    StartMode.Standard=>"Windows will start SimpleSyncRGB silently at sign-in.",
                    _=>"SimpleSyncRGB will only start when you open it."
                };
            }
            catch
            {
                startup.SelectedIndex=(int)active;
                help.Text="Startup change cancelled or denied. Check Windows Task Scheduler permissions.";
            }
            finally {startup.IsEnabled=true;}
        };
        var startLabels=Labels("Start at sign-in");
        startLabels.Children.Add(help);
        connect.Children.Add(Line(startLabels,startup));
        if(Update.Installed){
            Option(connect,"Automatically check for updates","Ask before installing. Check at startup and once a day.",
                ()=>Update.Automatic,value=>{Update.Automatic=value;return Task.CompletedTask;});
            var labels=Labels($"SimpleSyncRGB {Update.Current.ToString(3)}");
            updateText=Hint(updateStatus);
            labels.Children.Add(updateText);
            updateButton=new Button();
            updateButton.Click+=UpdateClick;
            connect.Children.Add(Line(labels,updateButton));
            ShowUpdateStatus(updateStatus);
        }
        stack.Children.Add(connect);
        return new ScrollViewer {Content=stack,HorizontalScrollMode=ScrollMode.Disabled};
    }
}
