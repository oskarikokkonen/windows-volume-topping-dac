DX1 II Volume

Plug the TOPPING DX1 II into USB and open DX1 II Volume.exe. The app starts
enabled. Find the speaker icon by the clock or under the tray arrow. Click it
to toggle the redirect. Right-click for Enabled and Exit.

While enabled, standard media volume keys control the DAC when it is the
default playback device in Windows. Volume Up and Down use the DAC's 1 dB
and 0.5 dB steps. Mute toggles the DAC. The keys return to Windows when you
choose a different default output or turn the app off.

The app links the default playback endpoint to the USB HID interface using
Windows' device container ID. The tray displays a waiting status when the
DX1 II is unavailable as the default output.

USB reports

The app identifies a DX1 II by USB ID 152A:8750, product name and the 17-byte
HID control collection. The code targets version 2 of the output-state
protocol, which was verified on the connected DX1 II.

TOPPING Home sends a WebHID output report with ID 0 and a 16-byte payload.
The Windows HID buffer includes the report ID before the payload.

Read output state
00 22 33 10 01 01 81 0A 00 00 00 00 00 00 66 77 00

Set headphone volume to -28 dB (example)
00 22 33 20 0C 03 81 0A 00 00 02 C6 00 00 66 77 00

The device returns 12 frames for the state read. Frame 2 describes its output
selection. Frames 3 through 6 hold the headphone, line-out, combined analog,
and optical volume levels. Frame 7 holds the analog and optical mute bits.
For writes, use operation 20, the target frame number, and the new value.
Volume values use tenths of a decibel above -99 dB, so 710 encodes -28 dB.

Protocol source
https://home.toppingaudio.com/

Build

Open PowerShell in the folder containing the source and run this command
with the Windows .NET Framework compiler.

& "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /optimize+ /unsafe /target:winexe /platform:anycpu /reference:System.Drawing.dll /reference:System.Windows.Forms.dll /resource:On.ico,On.ico /resource:Off.ico,Off.ico /win32icon:On.ico '/out:DX1 II Volume.exe' Program.cs Dx1Protocol.cs HidDevice.cs PlaybackOutput.cs
