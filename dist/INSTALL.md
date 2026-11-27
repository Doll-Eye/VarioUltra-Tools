# Installing the hello test update (not yet installed on the device)

What it is: `vario_update_hello.zip` is the complete official 1.42 application set plus one extra module,
`ntAppsHello.dll`, which adds a "hello" entry to the main menu showing "Hello from Oliver's reader".
It changes no operating system or bootloader files.

## Before you start
1. Back up the device's files first, with the file link, if anything on it matters.
2. Plug the device into its charger (the updater refuses to install without mains power).
3. Keep the official update zip (firmware/vb-varioultra-firmware-en-v1.42-20170915.zip) at hand.

## Install
1. Copy `vario_update_hello.zip` onto the device's storage.
2. On the device open Settings, System, Software Update (the update screen), and choose "hello" in the update files list.
3. Read the description; it says "VarioUltra 1.42 + Hello module (test)".
4. Tick "retain settings", so your User folder is kept.
5. Choose Prepare, wait for "ready to install", then Update now. The device restarts by itself.
6. Open the main menu. "hello" should be last. Press it: the cells show the greeting; any key leaves.

## Restore
1. Copy the official 1.42 zip onto the device and apply it the same way (retain settings ticked).
   That replaces the application folder with the stock one, which removes the hello module.
2. If NoteTaker will not start at all, the previous application folder is still on the device,
   renamed `VarioUltra_<date and time>_old`. The official zip is the way back.
