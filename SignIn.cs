using Microsoft.Win32;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace SimpleSyncRGB;

enum StartMode { Off, Standard, Early }

static class SignIn
{
    const string RunKey=@"Software\Microsoft\Windows\CurrentVersion\Run";
    const string Marker="SimpleSyncRGB: silent sign-in";
    const string Argument="--startup";
    static string Sid => WindowsIdentity.GetCurrent().User!.Value;
    static string Name => "SimpleSyncRGB - "+Sid;
    static string Exe => Environment.ProcessPath!;
    static string Command => $"\"{Exe}\" {Argument}";

    static dynamic Service()
    {
        dynamic scheduler=Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service",true)!)!;
        scheduler.Connect();
        return scheduler;
    }

    static dynamic? Find(dynamic folder)
    {
        try {return folder.GetTask(Name);}
        catch(COMException e) when ((uint)e.HResult==0x80070002) {return null;}
        catch(FileNotFoundException) {return null;}
    }

    public static StartMode Current()
    {
        using var run=Registry.CurrentUser.OpenSubKey(RunKey);
        if(run?.GetValue("SimpleSyncRGB")!=null) return StartMode.Standard;
        dynamic? task=Find(Service().GetFolder(@"\"));
        if(task is null) return StartMode.Off;
        return (bool)task.Enabled && (string)task.Definition.RegistrationInfo.Description==Marker
            ? StartMode.Early : StartMode.Off;
    }

    static dynamic Definition(dynamic scheduler)
    {
        dynamic definition=scheduler.NewTask(0);
        definition.RegistrationInfo.Description=Marker;
        definition.Principal.UserId=Sid;
        definition.Principal.LogonType=3; // Interactive token, no stored password.
        definition.Principal.RunLevel=0; // Least privilege.
        dynamic trigger=definition.Triggers.Create(9); // TASK_TRIGGER_LOGON
        trigger.UserId=Sid;
        trigger.Enabled=true;
        dynamic action=definition.Actions.Create(0);
        action.Path=Exe;
        action.Arguments=Argument;
        dynamic settings=definition.Settings;
        settings.DisallowStartIfOnBatteries=false;
        settings.StopIfGoingOnBatteries=false;
        settings.ExecutionTimeLimit="PT0S";
        settings.MultipleInstances=2; // Ignore new starts while running.
        settings.Priority=5; // Normal process priority.
        settings.Enabled=true;
        return definition;
    }

#if TESTING
    internal static string Preview()
    {
        dynamic scheduler=Service();
        _=Find(scheduler.GetFolder(@"\"));
        return Definition(scheduler).XmlText;
    }
#endif

    static void ChangeTask(bool enable)
    {
        dynamic scheduler=Service();
        dynamic folder=scheduler.GetFolder(@"\");
        dynamic? task=Find(folder);
        if(task is not null && task.Definition.RegistrationInfo.Description!=Marker)
            throw new InvalidOperationException("A different task already uses the SimpleSyncRGB name.");
        if(enable)
        {
            dynamic definition=Definition(scheduler);
            folder.RegisterTaskDefinition(Name,definition,task is null ? 2 : 4,Sid,null,3,null);
        }
        else if(task is not null) folder.DeleteTask(Name,0);
    }

    // Only maintain a task owned by SimpleSyncRGB. Keep opt-outs and existing pairing data.
    internal static void MaintainInstallation(bool uninstall)
    {
        using var run=Registry.CurrentUser.CreateSubKey(RunKey);
        string? standard=run.GetValue("SimpleSyncRGB") as string;
        dynamic? task=Find(Service().GetFolder(@"\"));
        if(task is not null && (string)task.Definition.RegistrationInfo.Description==Marker)
        {
            string path=task.Definition.Actions.Item(1).Path;
            bool installed=string.Equals(path,Exe,StringComparison.OrdinalIgnoreCase);
            if(uninstall && installed)
                Apply(StartMode.Off,StartMode.Early).GetAwaiter().GetResult();
            else if(!uninstall && !installed && (bool)task.Enabled)
                Apply(StartMode.Early,StartMode.Early).GetAwaiter().GetResult();
            return;
        }
        if(uninstall)
        {
            if(string.Equals(standard,Command,StringComparison.OrdinalIgnoreCase))
                run.DeleteValue("SimpleSyncRGB",false);
            return;
        }
        var settings=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"SimpleSyncRGB");
        if(standard!=null || !File.Exists(Path.Combine(settings,"startup.initialized")))
            run.SetValue("SimpleSyncRGB",Command);
        Directory.CreateDirectory(settings);
        File.WriteAllText(Path.Combine(settings,"startup.initialized"),"1");
    }

    // Run before opening the tray or RGB drivers. The helper accepts no executable,
    // account, arguments or task definition from the caller.
    public static bool HandleHelper(string[] args)
    {
        if(args.Length==2 && args[1] is "--setup-startup" or "--cleanup-startup")
        {
            try
            {
                MaintainInstallation(args[1]=="--cleanup-startup");
                Environment.ExitCode=0;
            }
            catch {Environment.ExitCode=1;}
            return true;
        }
        if(args is [_, "--setup-early"]) {
            try { Apply(StartMode.Early,Current()).GetAwaiter().GetResult();Environment.ExitCode=0; }
            catch {Environment.ExitCode=1;}
            return true;
        }
        if(args.Length!=3 || args[1] is not ("--enable-signin-task" or "--remove-signin-task")) return false;
        Environment.ExitCode=1;
        try
        {
            if(args[2]==Sid)
            {
                ChangeTask(args[1]=="--enable-signin-task");
                Environment.ExitCode=0;
            }
        }
        catch { /* The normal instance reports the failure. */ }
        return true;
    }

    public static async Task Apply(StartMode mode, StartMode previous)
    {
        bool early=mode==StartMode.Early;
        using var run=Registry.CurrentUser.CreateSubKey(RunKey);
        if(early || previous==StartMode.Early)
        {
            try { ChangeTask(early); }
            catch(Exception e) when (e is UnauthorizedAccessException || (uint)e.HResult==0x80070005)
            {
                var info=new ProcessStartInfo(Exe) {UseShellExecute=true,Verb="runas"};
                info.ArgumentList.Add(early ? "--enable-signin-task" : "--remove-signin-task");
                info.ArgumentList.Add(Sid);
                using var helper=Process.Start(info) ?? throw new InvalidOperationException();
                await helper.WaitForExitAsync();
                if(helper.ExitCode!=0) throw new InvalidOperationException("Could not update the sign-in task for this user.");
            }
        }
        // Keep standard startup intact if registering the task fails or UAC is declined.
        if(mode==StartMode.Standard) run.SetValue("SimpleSyncRGB",Command);
        else run.DeleteValue("SimpleSyncRGB",false);
    }
}
