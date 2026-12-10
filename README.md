Overrides the default Windows volume key functionality when a Topping DAC is selected as the default output device to directly control the hardware volume of Topping DACs. Tested on the Topping DX1 II, but may also be compatible with other Topping devices.

## Build on Windows

1. On GitHub, choose **Code** > **Download ZIP** and extract it, or clone the
   repository.
2. Open PowerShell in the folder containing `Program.cs`.
3. Copy and run these commands. They use the Windows .NET Framework compiler.

   ```powershell
   $compiler = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
   & $compiler /nologo /optimize+ /unsafe /target:winexe /platform:anycpu `
       /reference:System.Drawing.dll /reference:System.Windows.Forms.dll `
       /resource:On.ico,On.ico /resource:Off.ico,Off.ico /win32icon:On.ico `
       '/out:DX1 II Volume.exe' Program.cs Dx1Protocol.cs HidDevice.cs PlaybackOutput.cs
   ```

This creates `DX1 II Volume.exe` in the same folder.

## Use the app

1. Connect the TOPPING DX1 II over USB and select it as your default output
   in Windows sound settings.
2. Run `DX1 II Volume.exe`. The app starts enabled. Look for the speaker icon
   near the clock or in the hidden icons menu.
3. Use your keyboard's volume and mute keys. Click the speaker icon to turn
   the app on or off. Right-click it to exit.

Windows handles the volume keys as usual when you turn off the app or switch
to another default output.
