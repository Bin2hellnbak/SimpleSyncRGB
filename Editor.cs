using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using System.Text.Json;

namespace SimpleSyncRGB;

public partial class App
{
    readonly DispatcherTimer editTimer=new(){Interval=TimeSpan.FromMilliseconds(85)};
    Action? updateEditor;
    static Color Paint(int rgb)=>Color.FromArgb(255,(byte)(rgb>>16),(byte)(rgb>>8),(byte)rgb);
    static string Hex(Color c)=>$"#{c.R:X2}{c.G:X2}{c.B:X2}";
    UIElement Editor()
    {
        var panel=new StackPanel {Spacing=12};
        var card=new Border {Background=(Brush)Resources["CardBackgroundFillColorDefaultBrush"],
            Padding=new Thickness(18),CornerRadius=new(12),Child=panel};
        var power=new ToggleSwitch {OnContent="On",OffContent="Off",MinWidth=90};
        var preview=new Border {Width=44,Height=44,CornerRadius=new(22),VerticalAlignment=VerticalAlignment.Center};
        var head=new StackPanel {Orientation=Orientation.Horizontal,Spacing=12};
        var caption=Labels("Lighting");
        var detail=Hint("");
        caption.Children.Add(detail);
        head.Children.Add(preview);
        head.Children.Add(caption);
        panel.Children.Add(Line(head,power));
        var mode=new ComboBox {ItemsSource=new[]{"Solid","Rainbow cycle","Rainbow wave","Follow Windows accent colour","Follow monitor colour","Vendor profile"},MinWidth=240};
        string[] effects=["solid","cycle","wave","accent","monitor","profile"];
        var level=new Slider {Minimum=1,Maximum=100,StepFrequency=1,Value=100,VerticalAlignment=VerticalAlignment.Center};
        var percent=new TextBlock {MinWidth=42,TextAlignment=TextAlignment.Right};
        var brightness=Line(level,percent);
        var colour=new Button {Content="Choose colour",MinWidth=126};
        var picker=new ColorPicker {IsAlphaEnabled=false,IsAlphaSliderVisible=false,IsAlphaTextInputVisible=false,
            IsMoreButtonVisible=false,IsColorChannelTextInputVisible=true,IsHexInputVisible=true};
        var flyout=new Flyout {Content=picker};
        colour.Flyout=flyout;
        var palette=new StackPanel {Orientation=Orientation.Horizontal,Spacing=6,VerticalAlignment=VerticalAlignment.Center};
        var colours=Line(palette,colour);
        panel.Children.Add(Line(Labels("Effect"),mode));
        var hint=Hint("");
        panel.Children.Add(hint);
        panel.Children.Add(colours);
        panel.Children.Add(brightness);
        var fade=new Slider {Minimum=0,Maximum=Engine.MaxFade,StepFrequency=Engine.FadeStep,
            SmallChange=Engine.FadeStep,LargeChange=250,IsThumbToolTipEnabled=false,Value=bridge.FadeMs};
        var seconds=Hint("");
        seconds.Opacity=1;
        seconds.MinWidth=60;
        seconds.TextAlignment=TextAlignment.Right;
        var row=Line(fade,seconds);
        row.ColumnDefinitions.Insert(0,new ColumnDefinition{Width=GridLength.Auto});
        Grid.SetColumn(fade,1);Grid.SetColumn(seconds,2);
        row.Children.Add(new TextBlock{Text="Fade time",VerticalAlignment=VerticalAlignment.Center});
        panel.Children.Add(row);
        string Label(double ms)=>ms==0?"Instant":$"{ms/1000:0.00} s";
        seconds.Text=Label(fade.Value);
        bool updatingFade=false,savingFade=false;
        var saveFade=new DispatcherTimer{Interval=TimeSpan.FromMilliseconds(180)};
        fade.ValueChanged+=(_,e)=>{
            seconds.Text=Label(e.NewValue);
            if(updatingFade) return;
            saveFade.Stop();saveFade.Start();
        };
        saveFade.Tick+=async (_,_)=>{
            saveFade.Stop();
            savingFade=true;
            try {await bridge.SetFade((int)fade.Value);}
            catch {status.Text="Could not save the fade time.";}
            finally {savingFade=false;Refresh();}
        };
        var names=Microsoft.UI.Xaml.Automation.AutomationProperties.SetName;
        names(fade,"Fade time in milliseconds");
        names(power,"Lighting power");names(mode,"Effect");names(level,"Brightness");
        var selected=Paint(0xff6500);
        bool syncing=false,busy=false,dirty=false;
        void Display() {
            int value=(int)level.Value;
            percent.Text=value+"%";
            bool vendor=mode.SelectedIndex==5;
            bool rainbow=mode.SelectedIndex is 1 or 2;
            bool follow=mode.SelectedIndex is 3 or 4;
            hint.Visibility=follow?Visibility.Visible:Visibility.Collapsed;
            hint.Text=mode.SelectedIndex==3?"Uses the Windows accent and your fade time.":
                !bridge.HasVendor?"Enable iCUE, Chroma or Aura below to follow your display.":
                bridge.ScreenUnavailable?"Waiting for the primary display…":
                "Primary display · Fast automatic fade · Screen colours stay on this PC";
            row.Visibility=mode.SelectedIndex==4?Visibility.Collapsed:Visibility.Visible;
            colours.Visibility=rainbow || follow?Visibility.Collapsed:Visibility.Visible;
            brightness.Visibility=vendor?Visibility.Collapsed:Visibility.Visible;
            detail.Text=vendor?"Choose a colour to start syncing":!power.IsOn?"Lights off":
                mode.SelectedIndex==4?"Main display":rainbow?mode.SelectedItem!.ToString():Hex(selected);
            preview.Opacity=power.IsOn && !vendor?1:.45;
            if(rainbow) {
                var gradient=new LinearGradientBrush{StartPoint=new(0,0),EndPoint=new(1,1)};
                int[] stops=[0xff5050,0xffd52d,0x24e58e,0x168aff,0xbe5eff];
                for(int i=0;i<stops.Length;i++)gradient.GradientStops.Add(new GradientStop{Color=Paint(stops[i]),Offset=i/4d});
                preview.Background=gradient;
            } else if(mode.SelectedIndex==4) {
                int sample=Math.Max(0,bridge.Preview);
                preview.Background=new SolidColorBrush(Color.FromArgb(255,(byte)sample,(byte)(sample>>8),(byte)(sample>>16)));
            } else preview.Background=new SolidColorBrush(vendor?Paint(0x858585):selected);
            colour.Content=vendor?"Choose colour":Hex(selected);
        }
        void Queue(bool on=true) {
            if(syncing) return;
            syncing=true;
            if(on && mode.SelectedIndex!=5) power.IsOn=true;
            syncing=false;
            Display();
            dirty=true;
            if(!editTimer.IsEnabled) editTimer.Start();
        }
        editTimer.Tick+=async (_,_)=>{
            if(busy) return;
            editTimer.Stop();
            if(!dirty || quitting) return;
            dirty=false;busy=true;
            int index=mode.SelectedIndex;
            if(index<0){busy=false;return;}
            var body=index==5 ? """{"release":true}""" : JsonSerializer.Serialize(new {
                state=power.IsOn?"ON":"OFF",brightness=(int)level.Value,effect=effects[index],
                color=new {r=selected.R,g=selected.G,b=selected.B}});
            bool vendorsOnly=index==5 || (power.IsOn && index is 1 or 2);
            try {
                int code=await Task.Run(()=>bridge.Manual(body,vendorsOnly));
                status.Text=code switch {
                    204=>"",404=>index==4?"Enable a vendor lighting system for monitor sync.":vendorsOnly?"Enable a vendor below to use this effect.":"Enable a lighting system below.",
                    _=>"Some devices are reconnecting. Check their status below."};
            } catch {status.Text="Could not apply lighting. Check the device settings below.";}
            finally {busy=false;Refresh();}
        };
        void Choose(Color c) {
            if(syncing) return;
            selected=c;
            syncing=true;mode.SelectedIndex=0;syncing=false;
            Queue();
        }
        foreach(int value in new[]{0xff3f00,0xff3057,0xffba32,0x27dc87,0x00c6ff,0x2563ff,0x9d54ff,0xffffff}) {
            Color c=Paint(value);
            var chip=new Button {Width=30,Height=30,MinWidth=0,Padding=new Thickness(0),CornerRadius=new(15),
                Content=new Border {Width=23,Height=23,CornerRadius=new(12),Background=new SolidColorBrush(c)}};
            names(chip,Hex(c));ToolTipService.SetToolTip(chip,Hex(c));
            chip.Click+=(_,_)=>Choose(c);
            palette.Children.Add(chip);
        }
        flyout.Opening+=(_,_)=>{syncing=true;picker.Color=selected;syncing=false;};
        picker.ColorChanged+=(_,e)=>{if(flyout.IsOpen) Choose(e.NewColor);};
        power.Toggled+=(_,_)=>{
            if(syncing) return;
            if(mode.SelectedIndex==5){syncing=true;mode.SelectedIndex=0;syncing=false;}
            Queue(false);
        };
        mode.SelectionChanged+=(_,_)=>Queue();
        level.ValueChanged+=(_,_)=>Queue();
        updateEditor=()=>{
            if(!saveFade.IsEnabled && !savingFade && fade.Value!=bridge.FadeMs) {
                updatingFade=true;
                fade.Value=bridge.FadeMs;
                updatingFade=false;
            }
            if(dirty || busy || flyout.IsOpen || mode.IsDropDownOpen) return;
            syncing=true;
            var state=bridge.Current();
            bool vendor=state is {Controlled:false};
            bool available=state!=null || bridge.DynamicEnabled;
            card.Visibility=available?Visibility.Visible:Visibility.Collapsed;
            power.IsEnabled=mode.IsEnabled=level.IsEnabled=colour.IsEnabled=available;
            palette.IsHitTestVisible=available;
            card.Opacity=available?1:.55;
            power.IsOn=state?.Enabled==true;
            mode.SelectedIndex=bridge.FollowAccent?3:vendor?5:state?.Effect switch {"cycle"=>1,"wave"=>2,"monitor"=>4,_=>0};
            if(state!=null) {
                selected=Color.FromArgb(255,(byte)state.R,(byte)state.G,(byte)state.B);
                level.Value=state.Level==0?100:state.Level;
            }
            Display();
            syncing=false;
        };
        return card;
    }
}
