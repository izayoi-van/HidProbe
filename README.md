# HidProbe

HidProbe is a Windows desktop tool for inspecting HID input reports from barcode scanners, wireless receivers, and other devices. Compare idle traffic with reports captured during a scan to see whether a specific interface carries barcode data.

**[Download HidProbe.exe for Windows (latest version)](https://github.com/izayoi-van/HidProbe/releases/latest/download/HidProbe.exe)** · [Release notes](https://github.com/izayoi-van/HidProbe/releases/latest)

## Quick start

HidProbe starts in Simplified Chinese. Use the language menu at the top of the window to choose **简体中文**, **繁體中文**, or **English** before or after a test. Switching languages keeps the selected interface and captured data. The preview and new reports use the selected language.

1. Run `HidProbe.exe`. Choose a device by its product name and VID/PID, then select an interface and HID collection. **Interface details** (查看接口信息) shows the available collections without starting capture.
2. Select a mode and click **Start** (开始检测). Capture stops after two minutes at most. Both modes work offline.
3. Review the result in the window. **View / save report** (查看 / 保存报告) opens a preview. Saving a file is optional.

| Mode | How to use it | What to look for |
| --- | --- | --- |
| Scan test (扫码测试) | Leave the scanner idle for three seconds. Scan `000`, `abcdef`, and `MI01-7K39` in order. Wait two seconds after each scan and confirm with the mouse. | Check which samples appeared only during the corresponding scan. |
| Raw data (原始数据) | Operate the device and compare the incoming bytes. Pause the live view to inspect a packet while capture continues. Click **Stop** (停止采集) to finish. | Watch for changes in the report ID, length, or payload. |

For more details, see the [Simplified Chinese guide](docs/Usage.md). If the scanner has trouble reading the screen, download the [printable test card](docs/TestCodes.html), open it in a browser, choose a language, and print it.

## Build

On Windows, install Visual Studio 2019 or compatible MSBuild tools with the **.NET desktop development** workload and the **.NET Framework 4.6.1 targeting pack**. HidProbe uses Windows Forms and Windows APIs. It has no third-party NuGet dependencies.

Open [HidProbe.sln](HidProbe.sln), select **Release / Any CPU**, and build the solution. Alternatively, run the following command from the repository root in Developer PowerShell for Visual Studio.

```powershell
MSBuild.exe .\HidProbe.sln /t:Build /p:Configuration=Release /p:Platform="Any CPU"
```

The application is written to `src\bin\Release\HidProbe.exe`. It requires .NET Framework 4.6.1 or later.

## Run the tests

After building the solution, run the console test suite from the repository root.

```powershell
.\tests\bin\Release\HidProbe.Tests.exe
```

The tests use simulated devices and local named pipes to check interface filtering, device selection, sample matching, language switching, report generation, and interrupted reads. Exit code `0` indicates success. Use a physical scanner to verify how a specific device reports scans.

## Choosing an interface

- For a device with multiple collections, HidProbe prefers a readable [bar code scanner collection](https://usb.org/sites/default/files/pos1_02.pdf#page=10) (`008C/0002`) when you select the device. A vendor-defined collection may also carry scan data. You can select it manually.
- The Newland OY26-RF receiver (`1EAB:3303`) has a preset for `MI_01` and scan test mode. It never starts capture automatically. If the selected device disappears, choose a device again after reconnecting it.
- The last sample, `MI01-7K39`, is just test text. It works with any interface number.
- **Interface details** and **View / save report** show the manufacturer in the interface list when available. Device paths and serial numbers are hidden by default. Use the checkbox to reveal them in the preview only. Saved reports and copied summaries omit both.

## Interpreting results

- A scanner usage identifies how the device describes its collection. It cannot establish end-to-end HID POS compatibility. An open failure, an interrupted read, and a successful capture with zero reports have different results.
- A scan counts as a match when the sample appears in a single report during the confirmed step and is absent from the idle period and other confirmed steps. A repeated sample is marked separately. The matcher checks ASCII and UTF-16. Split reports and proprietary encodings may require manual inspection.
- Raw mode shows report and byte counts, receive rate, and up to 512 bytes per report in HEX and ASCII. Search for HEX bytes or case-sensitive UTF-8 text, optionally narrowing results by report ID (`00`–`FF`, blank for all). HEX includes the ID. The ASCII preview and text search start at byte 2.
- The live view shows the latest 10 matches among the last 120 reports. Live filters are locked to prevent scanner keystrokes from changing them. Set filters before capture, use **Pause view** to edit them while capture continues, or filter after stopping. Click **Resume view** before scanning again. Filters leave the totals and saved reports unchanged.

## Reports and privacy

HidProbe remembers the language selection in `%LOCALAPPDATA%\HidProbe\language.txt` for the current Windows user. This file stores only the language code.

The preview opens with a **summary** containing the timestamp, device and interface identifiers, counts, and result. **Copy summary** (复制摘要) copies only that summary, even when the full report is visible.

Select **Full report** (完整报告) to inspect or save the capture log and retained packets. Saved files use UTF-8 text. Click the saved filename to locate it in File Explorer. HidProbe does not upload reports.

HidProbe reads input reports only from the selected collections and leaves device settings unchanged. It displays metadata only for keyboards, mice, button collections, and collections with an unknown usage.

Saved reports can contain barcode text and raw device data. Use the supplied test codes and keep customer data and diagnostic reports out of the repository.
