# SabhaMujic administrator guide

For SabhaMujic administrators: adding music, organising it, tuning Smart Loop, and managing accounts, phones and backups. Installing and first-run setup are in [SETUP.md](SETUP.md); problems are covered in [TROUBLESHOOTING.md](TROUBLESHOOTING.md).

## Signing in

Volunteers use SabhaMujic on the PC without signing in. The administration screens need an administrator:

- **Sign in:** click **Admin sign-in** at the top right of the window, enter your **User name** and **Password**, and click **Sign in**. **Admin** appears in the left-hand menu.
- **Sign out:** click your name at the top right → **Sign out**.
- **Automatic sign-out:** after about **15 minutes** without anyone using the app, the administrator is signed out. The app says the administrator session has ended, the **Admin** menu item disappears, and the music keeps playing. Sign in again to carry on.

Everything in this guide is in the desktop app under **Admin**, unless it says otherwise. The iPhone remote is for administrators only; its **Upload** tab imports music and adds categories.

## Who can do what

| | Anyone at the PC (no sign-in) | Administrator |
|---|---|---|
| Browse and search the library, play tracks | ✓ | ✓ |
| Control playback: play, pause, stop, next, previous, seek, volume, mute, loop mode, crossfade | ✓ | ✓ |
| Edit the queue, create and edit playlists | ✓ | ✓ |
| Import music, manage categories and tracks, set loop points | | ✓ |
| Manage administrator accounts and phones | | ✓ |
| Use the iPhone remote | | ✓ |

SabhaMujic accounts are separate from Windows accounts. The service checks every action, whichever app or phone asks.

## Look and feel

SabhaMujic is dark by default. The sun/moon button at the top right switches between dark and light. The choice is remembered on each PC (for each Windows user) and on each phone. The app uses the Inter font, which comes with SabhaMujic; if it can't be loaded, Windows shows Segoe UI and the iPhone its own system font instead.

On the PC, the left-hand menu has **Library**, **Queue**, **Playlists** and, while an administrator is signed in, **Admin**. On the iPhone, the bar at the bottom has **Now Playing**, **Queue**, **Library**, **Playlists** and **Upload**.

## Importing music

**Admin → Import music**:

1. Click **Add files…** and choose audio files. Supported formats: **MP3, WAV, M4A, AAC, FLAC and WMA**, up to **1 GB per file**. Other file types are refused.
2. For each file, adjust the **Title** (the file name by default) and **Artist** (optional), and tick its categories (as many as you like). To give several files the same categories, set **Categories for new files** before adding them, or set it and click **Apply to all**.
3. Click **Start import**. Each file is uploaded to the service, which first checks that it really decodes as audio (a renamed non-audio file is rejected). It then stores the file in the protected library and starts the Smart Loop analysis. The status column follows these stages: uploading, validating, storing, analyzing, done. **Cancel** stops the uploads still in progress. Signing out (or forgetting the phone that uploads) also cancels that session's unfinished uploads.

Notes:

- **Duplicates**: a file whose content is byte-for-byte identical to a track already in the library is not added again; it shows **Already in library**. A re-encoded or trimmed copy of the same song is a different file and is imported as a new track.
- The service keeps imported files in `C:\ProgramData\SabhaMujic\library`, under content-based names. Keep your original files somewhere safe as well, ideally where volunteers can't reach them. The app never gives files back out.
- The desktop app uploads the files one after another; the service accepts at most 2 uploads at a time per signed-in admin.
- On the iPhone, use the remote's **Upload** tab. Pick files from the Files app, edit the title and artist, tap the categories you want (any number) and upload.

## Categories

A track can be in **several categories** (for example both "Dhun" and "Morning"). Each category is a tab at the top of the **Library**, and a track shows a coloured tag for each of its categories.

**Admin → Categories**: **New category**, the up/down arrows to change the order of the Library tabs, and **Delete**. Type in a category's name box to rename it: it saves by itself (when you press Enter, leave the box, or stop typing for a moment). Category names must be unique. Deleting a category removes it from its tracks but doesn't delete the tracks.

### Edit mode: categorise many tracks at once

The quickest way. In the **Library** (or inside any **playlist**), click **Edit**. Every track becomes a row with:

- its **title** and **artist** in boxes you can type in;
- **a tick box for every category** (one column per category, with its coloured dot);
- a **delete** button in the Library, or a **remove from playlist** button in a playlist.

**Everything saves as you go**; there's no Save button. A small "Saving… / Saved" note shows it worked. If a change can't be saved, it's undone on screen and a message says why. **Esc** in a box puts the old text back. A title can't be empty.

To change many tracks at once, tick the boxes at the left of the rows and use the bar that appears: **Add category ▾**, **Remove category ▾**, **Delete N tracks…** (Library) or **Remove N from playlist** (playlist). **+ New category** adds a new column. Click **Done** to leave edit mode.

Also in edit mode, each category tab in the Library has a **×** to delete that category, and right-clicking a tab offers **Add tracks…** and **Delete category…**.

Other ways, for one track or one category:

- **From a track:** right-click a track → **Categories…**, tick its categories. **Admin → Tracks** has the same ticks, and its title and artist boxes also save by themselves.
- **From a category:** **Admin → Categories** → **Add tracks…**, or right-click its Library tab → **Add tracks…**.

All of these only show while an administrator is signed in.

### Deleting

- **A track** (removes it from the library, every playlist and the queue): edit mode's delete button, the bulk bar, or right-click → **Delete track…**. You're asked to confirm.
- **A category**: see above. Its tracks stay.
- **Remove from a playlist** (the track stays in the library): edit mode, the bulk bar, or right-click in the playlist. No question is asked, but an **Undo** button shows for 5 seconds.

## Tracks and Smart Loop

**Admin → Tracks** lists the library with a search box. Select a track to:

- edit its **Title**, **Artist** and **Categories** (**Save**);
- **Delete track…**: removes it from the library, from all playlists and from the queue, and deletes the stored file. If it is playing, playback moves on to the next track.

### How Smart Loop works

With the loop mode set to **Smart Loop**, the current track repeats seamlessly instead of ending. After import, the service analyses each track automatically:

- it trims silence at the start and end;
- it looks for a section that can repeat seamlessly (a "loop region"), skipping the intro and outro, and picks a short crossfade for the seam;
- it rates how sure it is as a **confidence** percentage. Below 40 %, it doesn't trust the region and instead loops the whole track (without the silence) with a 2-second crossfade.

The **Smart Loop** panel for the selected track shows the analysis status ("Waiting for analysis", "Analyzing…", "Analysis complete" or "Analysis failed (the whole trimmed track loops)"). It also shows the current loop, for example "Automatic: 0:12 → 3:45, crossfade 0.25 s, confidence 72%".

### Overriding the loop points

If the automatic loop sounds wrong, play the track and note where a good repeat starts and ends, in seconds. Then:

1. Enter **Loop start (s)**, **Loop end (s)** and **Seam crossfade (s)**. Decimals are allowed, and values are applied when you leave a box.
   - Start must be 0 or more and end after start, at most the track length.
   - The crossfade must be between 0 and half the loop length.
2. Click **Save manual loop**. The panel now says "Manual: …".

**Use automatic loop** removes your override and goes back to the analysis. **Re-analyze** runs the analysis again, for example after an update to SabhaMujic. A manual override is never lost to a re-analysis; it stays until you click **Use automatic loop**.

A change to the loop points (or a finished re-analysis) also reaches the track that is playing: it applies from the next loop seam that hasn't started yet. A seam already crossfading finishes as before.

## Playback settings

These are on the now-playing bar for everyone, and the service keeps them across restarts:

- **Loop mode** cycles **Off → Smart Loop → Repeat queue**. Off plays the queue once and stops; Smart Loop repeats the current track's loop region; Repeat queue starts the queue again from the top when it ends.
- **Crossfade** between tracks: 0–12 seconds (6 by default). Silence at the end of a track is skipped, so the fade starts where the music actually ends.
- **Volume** and **mute**.

## Audio output (Dante Virtual Soundcard)

**Admin → Audio output** chooses where SabhaMujic plays. **Windows default** (the first choice) follows the PC's default sound output. Below it is every playback device the PC has, for example **Dante Virtual Soundcard**. Picking one applies it straight away and is remembered after restarts. **Refresh** reloads the list.

For Dante:

1. In **Dante Virtual Soundcard**, choose **WDM** mode (not ASIO) and start it. In Dante Controller, route the PC's transmit channels **1 and 2** to the console or amp.
2. In SabhaMujic, **Admin → Audio output** → choose **Dante Virtual Soundcard**.

SabhaMujic sends left and right to Dante channels 1 and 2. Any other channels stay silent, whatever channel count DVS is set to. It also matches whatever sample rate DVS uses (44.1, 48, 88.2 or 96 kHz).

**If the chosen device goes away** (DVS stopped, the network down, the device disabled), playback carries on through the Windows default output. An amber banner on the PC and the phone says so: "Dante Virtual Soundcard isn't available, so playing on Speakers…". When the device comes back, SabhaMujic switches back to it by itself, usually within a few seconds. A red banner means no output works at all; SabhaMujic keeps retrying.

This hasn't been tried with a real Dante setup yet (see [TESTING.md](TESTING.md)).

## Playlists and the queue

Playlists are shared: every user sees and can edit the same playlists. On **Playlists**: **New playlist**, **Rename**, **Delete**, reorder tracks (drag or the arrows), remove tracks, **Add to queue** and **Replace queue**. To add a track to a playlist, right-click it in the library → **Add to playlist**.

The queue is shared by the desktop app and every iPhone; changes appear everywhere at once. **Clear** removes everything except the track playing now.

Playback runs in the service. Closing the app, signing out (or being signed out after 15 minutes) or locking an iPhone doesn't stop the music. After a service restart, the queue comes back stopped at the track that was current; press **Play** to continue near where it was. The position is saved when the service stops and whenever the queue or a setting changes, so after a crash it continues from the last save.

## Administrator accounts

Only administrators have accounts; volunteers use the PC without one. **Admin → Administrators**:

- **Create user**: a user name (1–64 characters, unique regardless of upper and lower case) and a password (at least 8 characters). New accounts are always administrators.
- **Reset password…**: sets a new password (enter it twice) and signs that account out everywhere, including its phones. If you change your own password, only the session you are using stays signed in.
- **Delete**: removes the account and signs it out. You can't delete your own account, and the last administrator can't be deleted.

After 5 wrong passwords for the same user name within 5 minutes, sign-in for that name is paused for a few minutes (the app says "Too many sign-in attempts. Please wait a minute and try again.").

Keep at least **two administrator accounts**. If no administrator can sign in, a Windows administrator can reset an administrator password on the PC with **Forgot admin password?** on the sign-in screen (see [TROUBLESHOOTING.md](TROUBLESHOOTING.md#forgotten-administrator-password)).

After an upgrade from version 1, old volunteer accounts are still listed here with the role "Volunteer". They aren't needed any more; delete them. An old administrator PIN still works, but change a short one to a password of at least 8 characters.

## Phones (iPhone remote)

The iPhone remote is for administrators only. A phone is set up once (certificate), then an administrator signs in on it with their user name and password; see [SETUP.md](SETUP.md#set-up-an-iphone-administrators-only).

**Admin → Phones**:

- **Set up a phone** shows the setup page address and its QR code, the remote's address, and the certificate fingerprint to compare on the phone.
- **Remembered phones** lists the phones where someone ticked **Remember this phone** when signing in, with when they were remembered and last seen. A remembered phone stays signed in for about 180 days, counted again each time it is used.
- **Forget…** signs that phone out at once and removes it from the list. Forget a lost or replaced phone straight away. The phone needs the password again to be used.

A phone signed in **without** "Remember this phone" isn't listed. Its sign-in lasts until Safari is closed, and at most 12 hours. **Sign out** on a phone (tap your name at the top right) signs it out and, if it was remembered, removes it from this list.

Phones that were paired as Volunteer in version 1 no longer work; the phone says "Only administrators can use the SabhaMujic phone remote." Forget them here.

## Backups

The things worth backing up are in `C:\ProgramData\SabhaMujic`:

| Folder | Contents | Back up? |
|---|---|---|
| `data` | the database: accounts (passwords stored as salted hashes), library entries, categories, playlists, loop points, remembered phones, settings, audit log | **Yes** |
| `library` | the imported audio files | **Yes** |
| `certs` | the iPhone remote's certificate authority (`ca.cer`) and its keys (`ca.key`, `leaf.pfx`, encrypted for this PC) | **Yes**, for restoring on the same PC (see below) |
| `uploads` | unfinished uploads | No |
| `logs` | service logs | No |

`data` and `library` belong together: back them up at the same time, with the service stopped, so the database and files match. Back up `certs` with them: restored on the same PC, it saves every iPhone from installing and trusting a new certificate.

1. Open **PowerShell as administrator**. `data`, `library` and `certs` are locked to the service, SYSTEM and administrators, so a normal window gets "Access denied".
2. Stop the service (this stops playback):

   ```powershell
   Stop-Service SabhaMujic
   ```

3. Copy the folders to the backup drive (replace `E:\SabhaMujic-backup` with your own location):

   ```powershell
   robocopy "$env:ProgramData\SabhaMujic\data"    "E:\SabhaMujic-backup\data"    /MIR
   robocopy "$env:ProgramData\SabhaMujic\library" "E:\SabhaMujic-backup\library" /MIR
   robocopy "$env:ProgramData\SabhaMujic\certs"   "E:\SabhaMujic-backup\certs"   /MIR
   ```

   `/MIR` makes the backup an exact mirror, including deletions. Robocopy exit codes below 8 mean success.
4. Start the service again:

   ```powershell
   Start-Service SabhaMujic
   ```

The backup holds the music as plain audio files. Keep it where volunteers can't copy it.

**Restore** (with SabhaMujic installed): stop the service, copy the folders back into `C:\ProgramData\SabhaMujic` with the same `robocopy` commands (source and destination swapped), then start the service. The service locks the folders again when it starts. Copy real folders: if a folder ends up as a junction or link, or owned by another account, the service refuses to start (see [TROUBLESHOOTING.md](TROUBLESHOOTING.md#setup-stops-or-the-service-wont-start-because-of-the-data-folder)).

**Certificates on a new PC**: the keys in `certs` are encrypted with Windows DPAPI for the PC (the Windows installation) they were made on, so `certs` can't be moved to another PC; restore only `data` and `library` there. If `certs` is missing or can't be decrypted, the service creates a new certificate authority, and every iPhone must remove the old profile, install and trust the new one, and sign in again.

## Service settings

The service reads its settings from, in order of precedence, the service command line (`--SabhaMujic:Key=value`), environment variables (`SabhaMujic__Key`, with `__` between parts), and `appsettings.json` next to the service exe (`C:\Program Files\SabhaMujic\Service\appsettings.json`). Normally nothing needs to be set.

| Setting | Default | Meaning |
|---|---|---|
| `SabhaMujic:DataRoot` | `%ProgramData%\SabhaMujic` | Data folder |
| `SabhaMujic:PipeName` | `SabhaMujic.v1` | Desktop app connection; the app always uses the default, so don't change it |
| `SabhaMujic:Remote:Enabled` | `true` | Run the iPhone remote |
| `SabhaMujic:Remote:HttpsPort` | `8443` | Remote port (HTTPS) |
| `SabhaMujic:Remote:BootstrapEnabled` | `true` | Serve the plain-HTTP setup page |
| `SabhaMujic:Remote:BootstrapPort` | `8080` | Setup page port |

An invalid value (a port outside 1–65535, the same port twice, a flag other than `true`/`false`) stops the service at startup, before its own log starts. The message naming the setting is in **Event Viewer → Windows Logs → Application** (source **.NET Runtime**), or on screen when you run `SabhaMujic.Service.exe` by hand. The firewall rules created by the installer only cover 8443 and 8080; if you change the ports, allow the new ones yourself.

### Turning the iPhone remote off

1. In **Notepad run as administrator**, create `C:\Program Files\SabhaMujic\Service\appsettings.json` with:

   ```json
   { "SabhaMujic": { "Remote": { "Enabled": false } } }
   ```

2. In **PowerShell (admin)**: `Restart-Service SabhaMujic`. Nothing listens on 8443 or 8080 any more; the desktop app is unaffected.

To turn it back on, delete the file (or set `true`) and restart the service. The installer doesn't install or remove this file. To keep only the setup page off (once all iPhones are set up), set `"BootstrapEnabled": false` instead; new iPhones then can't install the certificate.

## Where things are

| What | Where |
|---|---|
| Program files | `C:\Program Files\SabhaMujic\Service` and `C:\Program Files\SabhaMujic\App` |
| Data root | `C:\ProgramData\SabhaMujic`, owned by Administrators. `data`, `library`, `uploads`, `certs`: only the service, SYSTEM and administrators. `logs`: standard users can read the logs; only the service (and administrators) can write there |
| Service settings (optional) | `C:\Program Files\SabhaMujic\Service\appsettings.json` (see [Service settings](#service-settings)) |
| Service logs | `C:\ProgramData\SabhaMujic\logs\sabhamujic-YYYYMMDD.log` (a new file each day or every 10 MB; the newest 14 files are kept) |
| Windows Event Log | **Event Viewer → Windows Logs → Application**, source **SabhaMujic.Service** (warnings and errors only) |
| Desktop app window and theme settings | `%LOCALAPPDATA%\SabhaMujic\desktop-settings.json` (per Windows user) |
| Service | **Services** (`services.msc`) → **SabhaMujic Playback Service**; in PowerShell: `Get-Service SabhaMujic` |

The service also records an audit trail (sign-ins, imports, account and phone changes) in its database. There is no screen for it yet.
