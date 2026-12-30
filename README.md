# SimpleSyncRGB

A standalone WinUI 3 tray app for Windows 11 x64. Control a PC's lighting locally with a colour picker, hex entry, presets, brightness, Rainbow cycle and Rainbow wave. Choose Vendor profile to release control. No server, account or Home Assistant installation is required.

## Get started

1. Install [SimpleSyncRGB-Setup-x64.exe](https://github.com/Bin2hellnbak/SimpleSyncRGB/releases/latest/download/SimpleSyncRGB-Setup-x64.exe) on Windows 11 x64. This is the only file you need. Keep your internet connection active while Setup downloads any missing components. The installer is unsigned.
2. When SimpleSyncRGB opens, turn on the brands you use and pick a colour. The app links to the vendor software if you need it. For direct ASUS support, select **Set up direct ASUS lighting** and approve the Windows prompt. Expand Devices to select individual devices or rescan. Allow SimpleSyncRGB in iCUE and Chroma Apps if prompted. Turn off Device Memory Mode for Corsair devices.
3. Close the window to keep the tray app running. Right-click the tray icon for **Open app**, **Turn off** or **Turn on**, **Effect** and **Exit**. The Effect submenu marks the current mode and lists the effects supported by your enabled lighting systems. Selecting an effect turns the lights on at the saved brightness. Vendor profile hands control back to the vendor apps. The power command appears once a lighting system is enabled and preserves your colour, brightness and effect. Standard startup uses Windows sign-in. High priority uses a normal-permission sign-in task without a delay. Off disables automatic startup.

### Follow effects

Choose a single mode in **Lighting → Effect**. Existing accent followers keep that selection when upgrading. Choosing a different effect or a solid colour ends following. Power and brightness controls preserve the mode.

- **Follow Windows accent colour** uses the Windows accent and the normal fade time.
- **Follow monitor colour** samples the primary display locally, favours the strongest coloured regions and dims with the whole scene. In dark scenes, clusters of bright colours such as firelight give a dim glow. Black screens fade to fully off. Neutral screens produce neutral light. It uses a separate 160 ms fade. A stable scene slows sampling and stops repeated colour writes. Turning the lights off, switching modes, locking or sleeping stops sampling. The app retries when the display changes or capture is unavailable. Protected content may appear dark.
- Monitor sync requires an enabled vendor driver. Windows Dynamic Lighting settings are not a live video output. Direct Aura is needed for smooth ASUS transitions. The static Aura fallback updates at most once a second.

The Windows Desktop Duplication API supplies the primary display on the GPU. The app reads a 24 × 14 grid, never saves frames, and keeps sampled colours out of the DeskLink connection and saved settings. To control these modes from Home Assistant, update DeskLink on Windows and in HACS to 2.27 or later, restart Home Assistant, and open the existing **PC RGB** light.

### Updates

The installed app checks GitHub 30 seconds after launch and daily. Open SimpleSyncRGB to check manually, turn off automatic checks or approve a new version. Updates require confirmation and restart the app in the tray. Existing settings stay in place. The installer downloads missing or changed component packs over HTTPS, so fresh installs need internet access. It checks SHA-256 digests against the published release. This trusts the GitHub repository and is not independent code signing. The optional Aura service and DeskLink update separately.

### Optional DeskLink integration

Exit DeskLink 2.22.3 or earlier before first launch. The app copies only existing lighting preferences from the previous DeskLink installation once. Install [DeskLink 2.23 or later](https://github.com/Bin2hellnbak/DeskLink/releases/latest) and enable **RGB → Control SimpleSyncRGB** for the existing PC RGB light in Home Assistant. Both apps run independently. Keep both running for remote control. When starting alongside DeskLink, SimpleSyncRGB allows up to 20 seconds for offline colour replay. Local controls take priority over the startup wait.

The local named pipe accepts only lighting requests from the same Windows account and session, including a temporary pre-lock fade. There is no inbound network listener or access to pairing keys. Local software running as you can also control the lights.

### Devices

- Corsair iCUE uses the official SDK with device and LED enumeration. iCUE must stay running.
- Razer Chroma uses the local Chroma SDK with direct O11 Dynamic Razer Edition support. Allow the app in Synapse.
- Direct ASUS lighting uses the Aura SDK from Armoury Crate. Choose **Set up direct ASUS lighting** in the app to download and verify the optional service. Approve the Windows prompt with the account you use for lighting. It retains the DeskLink Aura service name and protocol so existing installations work unchanged. The local service runs as LocalSystem with an account-restricted lighting pipe. The app itself runs without elevation. Without the service, supported Armoury Crate installations can use the slower Static, Single effect. Device support varies. If LightingService replaces its saved profile while direct control is active, SimpleSyncRGB reconnects ASUS independently during its regular health check. Retries are limited to avoid repeated device scans.
- Windows Dynamic Lighting is optional. Enabling it allows changes to Windows lighting settings for solid colours and power. Animated effects use vendor drivers. Windows settings use undocumented registry values and depend on hardware support.

### Lighting fades

Adjust **Fade time** from 0 (instant) to 5 seconds in 0.05-second steps. The default is 0.75 s. DeskLink 2.24 and its matching Home Assistant integration can read and change this setting. Each new fade uses the saved time. Lock and suspend are capped at 0.4 seconds and handing control back to vendor software at 0.75 seconds.

SimpleSyncRGB blends PC RGB changes over the selected duration on iCUE, Razer and direct Aura. Colour, power, brightness and rainbow effects transition locally. A busy driver can extend a fade slightly so the lights still show intermediate colours after a delay. If you change the target during a fade, the next fade starts from the current frame. Saved colours and effects fade up from black when the driver connects. The desktop app stores only the final target. Selecting Vendor profile fades out the SimpleSyncRGB layer before the vendor takes over.

Update both Windows installers for full ASUS wave blending. The static ASUS fallback and Windows Dynamic Lighting settings apply the final setting directly. Vendor apps and firmware control their own startup colours.

### Rainbow effects

Select **Rainbow cycle** for one shared colour that shifts through the spectrum every 18 seconds. **Rainbow wave** moves a gradient across each device in six seconds. Brightness and power preserve the effect. Pick a colour or **Solid** to stop it. Effects run locally on the PC and resume after reconnects. Update the Windows app and HACS integration together.

iCUE uses the reported LED positions, Chroma uses its device grids and direct Aura follows the SDK LED order. Single-zone devices cannot show a spatial gradient. For ASUS wave support upgrade the optional SimpleSyncRGB Aura service too. The older direct service shows a uniform cycle. Static Aura fallback holds one colour. Windows Dynamic Lighting settings are not animated.

When Windows locks or suspends, SimpleSyncRGB fades its active iCUE, Chroma and Aura lights to black without changing saved settings. Windows reports a manual lock after it occurs, so a vendor may switch to its onboard profile before the fade finishes. Configure onboard lock lighting as black where available. While locked, SimpleSyncRGB keeps its active lights dark and saves changes from Home Assistant for unlock. On wake it reopens the case, refreshes iCUE devices and starts a fresh Aura session before fading back to the latest requested state once Windows is unlocked. A light that was off stays off. Firmware lighting during sleep, Windows Dynamic Lighting preferences and vendor-managed profiles remain under their own control.

For the **Lian Li O11 Dynamic Razer Edition** (1532:0F13), SimpleSyncRGB keeps one direct connection to all 64 LEDs for Solid, Rainbow cycle, Rainbow wave and Off. Switching effects does not restart Chroma. SimpleSyncRGB holds one local Chroma session to keep Synapse from periodically overriding the case. Heartbeats carry no colours. The USB writer sleeps between solid colour changes and checks for lost control every five seconds. Selecting Vendor profile releases the case. The wave travels down the 24 front LEDs and continues from front to back along both 20-LED underside strips. SimpleSyncRGB scales each pixel to your chosen brightness. This sends temporary colour frames only and does not save a Synapse profile. The tray shows **O11D** during direct control. Other Razer devices can use Chroma concurrently. The layout follows the [O11D physical LED map](https://gitlab.com/signalrgb/signal-plugins/-/blob/master/Plugins/Razer/Razer_LianLi_Case.js).

**Device compatibility**

- Corsair uses SDK device IDs, names and physical LED coordinates. A controller can expose several fans as one device. Switching it off removes SimpleSyncRGB's colour layer. With Aura enabled, motherboard and GPU entries in iCUE are reserved for Aura. With iCUE enabled, Aura memory and Corsair-labelled devices are skipped. Razer-labelled devices are reserved for Chroma when enabled. Vendor aliases can still overlap. Disable duplicates manually and leave Windows Dynamic Lighting off when it competes for control.
- Chroma uses the local SDK catalogue and [model-specific effects](https://assets.razerzone.com/dev_portal/REST/html/md__r_e_s_t_external_09_device_specific.html) when a model ID and dimensions are available. Otherwise devices on a shared channel have one switch. If model detection fails, generic channels can appear even without attached hardware. Identical models can share a switch. The O11D reserves generic Chroma Link traffic to protect its custom wave. Other Chroma Link hardware needs a separate model endpoint to work alongside it.
- Direct Aura uses [SDK LED order and matrix dimensions](https://www.asus.com/microsite/aurareadydevportal/interface_aura_service_lib_1_1_i_aura_sync_device.html). Identical names and types are numbered in discovery order. Recheck switches after reordering identical devices. The slower fallback only covers motherboard and GPU, and won't override custom selections.


### ASUS recovery

After two consecutive ASUS SDK timeouts, SimpleSyncRGB pauses direct scans. A helper restart alone won't trigger another scan. Static lighting continues where available. When ASUS reports a returning device or its LightingService restarts, the app can try direct control again. To retry immediately, choose **Refresh devices** under ASUS.

SimpleSyncRGB remembers whether a motherboard and graphics card have participated in sync. It stores two flags locally in `aura.targets`, without device names. If one disappears, the ASUS row shows which one is missing. The app checks again with increasing delays of up to two minutes and reapplies the current lighting when ASUS makes the device available again. A working GPU can return to direct control while the motherboard is still missing.

The optional DeskLink Aura service from version 1.5.4 watches for ASUS SDK calls that stall for a full minute of awake time. Windows restarts just that helper after 15 seconds, backing off to 60 and then 120 seconds on repeated failures. The timer ignores sleep and idle time between RGB commands. Recovery leaves ASUS LightingService, iCUE and Chroma running. If a device stays missing, check whether Armoury Crate lists it in Aura Sync.

## Build

Use Windows 11 x64, the .NET 10 SDK and Inno Setup 6. The build script checks the pinned iCUE SDK archive and creates two installers under bin/Setup.

    ./installer/build.ps1 -Compiler "C:\Program Files (x86)\Inno Setup 6\ISCC.exe"
    dotnet run --project tests

### Publishing an update

Push the tested source to `main` with the same new three-part version in `SimpleSyncRGB.csproj` and `installer/release.txt`. The Windows installer workflow builds, tests and publishes the release automatically. No manual file upload is needed. A workflow-only change or manual run with the current version rehearses packaging without publishing. The build summary reports the total asset size.

The release includes the app installer, its checksum and small metadata files. GitHub hosts each dependency pack and the optional Aura installer at the release where it last changed. Keep those releases available. When releasing a new service, verify its installer and update the version, byte count and SHA-256 in `Update.AuraPackage` in a subsequent app release. The app only offers the pinned helper for new installations. Users on versions before 1.2.0 need to run the new setup once to get in-app updates.

For an isolated installer test, run `./installer/build.ps1 -Online -CheckPacks -Output bin/TestSetup` in PowerShell 7 with an empty output directory. The build removes its temporary publish and test folders.
