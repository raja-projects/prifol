# WinVal - how to use

## Install

1. Unzip the download. Keep `WinVal.Setup.exe` and the `payload` folder together.
2. Right-click `WinVal.Setup.exe` and choose **Run as administrator**.
3. If Windows warns, click **More info**, then **Run anyway**.
4. A window opens. Type a code, at least 8 characters, letters and numbers.
5. Confirm the code.
6. Write down the **recovery key** shown. Keep it somewhere safe.
7. Click OK. The window closes. Nothing else appears - WinVal runs in the background.

## Open WinVal

Press the Windows key, type `cmd`, press Enter. Then type:

    wv

Press Enter. Type your code. The WinVal window opens.

Nothing else opens WinVal. There is no tray icon and no desktop icon, on purpose.

## Add folders

In the WinVal window:

1. Click **Add folder**
2. Pick a folder on any drive
3. It is hidden straight away

Click **Remove** to take a folder off the list.

## Lock everything

Click **Lock all**. All folders hide again and the browser icon disappears.

Closing the window locks everything too.

## Private browser

In the window, click **Open browser**.

A browser opens with its own private profile. History stays in that profile, separate from your normal browsing. A **WinVal Browser** icon appears on your desktop.

Click that icon any time - it asks for your code first. Without the code, nobody opens it.

## Stop WinVal

    wv exit

It stays stopped until you type `wv` again or restart the PC.

## Uninstall

Settings, Apps, Installed apps, WinVal, Uninstall.

Choose an existing private local export folder. WinVal verifies the unencrypted export before asking whether to keep the encrypted container; keeping it is the default.

A `W:\WinVal-Retained-Move-...` folder is an interrupted copy preserved for review. It stays encrypted in the vault and is included in the verified uninstall export.

## If you forget the code

Use your recovery key. Keep it safe - without the code or the key, the folders stay hidden.

Review note: the copy-only backup component is not part of the installed app.
See SAFE-FILE-OPERATIONS.md for scope and synthetic test instructions.
