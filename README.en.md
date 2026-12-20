# LanBridge

[简体中文](README.md) · English

LanBridge transfers files directly between two Windows PCs on the same local network. No cloud storage or account is required. It supports 64-bit Windows 10 and 11 on a trusted private IPv4 network.

**[Download the Windows x64 ZIP](https://github.com/Deztal-Lite/LanBridge/releases/latest)**, extract it, and open `dist\LanBridge.exe`. The release includes the .NET runtime.

## Transfer files in three steps

1. **Open LanBridge on both PCs.** Connect both to the same trusted Wi-Fi or wired network. LanBridge starts in host mode. On the PC that holds the files, open **Settings**, turn on **Run as agent**, and save.
2. **Pair the PCs.** On the agent, choose **Show code** and leave the window open. On the host, select the agent and choose **Pair**. Verify that the fingerprints match, then enter the agent's six-digit code.
3. **Choose files.** On the agent, open **My shares** and add a folder. On the host, select the agent and share. Double-click a file to preview it, then select **Download** to save a copy.

## Working with files

![Selecting files in a writable share with sample data](docs/files.en.png)

| Task | On the host |
| --- | --- |
| Preview | Double-click a file or select it and press Space. Text and code previews show the first 256 KiB. PNG, JPEG and BMP previews support up to 8 MiB, 16 megapixels and 16,384 pixels per side. For PDFs, Office files and other formats, the preview shows file details and a download button. |
| Download several files | Use Ctrl or Shift to select files, or Ctrl+A to select all files on this page. Choose **Download** or press Ctrl+D and pick one destination folder. |
| Upload | Choose **Upload** or press Ctrl+U to select local files, or drag them from File Explorer onto the list. The folder refreshes after upload. |
| Delete files from the agent | Select files and choose **Delete** or press Delete. Check the device, path and list before confirming. **Deletion is permanent.** You can also remove one empty folder at a time. |
| Navigate and organize | Double-click folders to open them. Use Alt+Up or Backspace to go up, F5 to refresh and F2 to rename. Right-click to copy, move or create a folder. |

**Shares start as read-only.** For uploads and deletion, open **My shares** on the agent, select the folder and choose **Toggle access** to allow writing. File permissions are independent of remote power controls.

Each page holds up to 200 items. Four transfers can run at once and the rest wait in the queue. If a destination already exists, the task reports a conflict and preserves the original. To transfer files from a folder, open it and select its contents.

**Upgrading** · Quit LanBridge from the system tray on both PCs, replace the EXE in its current location, and reopen it. Preview requires version 1.4.0 or later on both PCs. Pairings and shares are stored under `%APPDATA%\LanBridge`. Choose Simplified Chinese, Traditional Chinese, English or Japanese in Settings and restart to apply.

Closing the window minimizes LanBridge to the system tray. To exit completely, right-click its tray icon and select **Quit**.

## Can't find the other PC?

- Check that both PCs are on the same trusted network and that Windows marks it as **Private**.
- On the host, choose **Scan network** or enter the agent's IPv4 address manually.
- If Windows Firewall blocks the connection, run the included `firewall.ps1` in an administrator PowerShell window on both PCs. It limits access to the specified subnet on private networks. The default is `192.168.31.0/24`; use `-Subnet` for your actual subnet, and `-Exe` if the executable isn't in `dist`. Don't forward ports on your router.

Default ports: UDP 39100 for discovery, TCP 39100 for control, and TCP 39101 for file transfer.

## Build from source

Install the .NET 9 SDK on Windows, then run this in the repository root:

~~~powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1
~~~

Open `dist\LanBridge.exe`. The first build may download runtime components. See the [test checklist (Chinese)](验收清单.md) for the self-test command and two-PC acceptance checks.

## Good to know

- Share only the folders you intend to expose. Connections use TLS after pairing, and the agent controls share permissions.
- You can pause, resume, or cancel an active transfer. After a disconnect or app exit, restart that transfer.
- Remote power controls are off by default. Leave them off unless you need them.

[MIT license](LICENSE) · [.NET and third-party notices](notices/)
