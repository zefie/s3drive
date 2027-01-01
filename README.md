# S3 Drive

Mounts S3 and MinIO buckets as Windows drives. A background service keeps the drives mounted, and a small window with a tray icon manages them.

## Install

Run `S3DriveSetup.exe`. It installs [WinFsp](https://winfsp.dev) (the driver that makes drives possible) if it is missing, then the service and the app. Windows 10 1809 or later, 64-bit.

Choose **Add drive**, enter the server (for example `http://192.168.1.10:9000`), the keys and a bucket, then **Save**. Leave the server empty for Amazon S3.

## How it behaves

- Drives are mounted by the service, so they are available before anyone signs in and stay mounted when the window is closed.
- A file you save goes to a local cache first and is uploaded a few seconds after it is closed. The window shows what is still uploading. If the PC is shut down or the server goes away first, the upload starts again on the next mount. A file that a program was still writing when the PC crashed is uploaded as far as it got.
- **Advanced info** shows speeds and the files in progress; hover over the tray icon for a short version. **⋯ > History** lists finished uploads and reads. Deleting and renaming aren't listed.
- S3 can't report how big a bucket may get. To see used and free space in Explorer, enter the server's capacity as **Drive size** under Advanced. The used space is counted by listing the whole bucket, which takes longer with very many files.
- Large files are sent in 5 MB pieces, 16 at a time by default. Change **Parallel uploads** under Advanced if that uses too much memory or bandwidth.
- The cache limit (under Advanced) can be smaller than a file you copy. Files waiting to upload are kept whatever their size, and the cache shrinks back within seconds of the upload. The disk must have room for the file meanwhile, and the least recently used files leave the cache first.
- If the server is unreachable, the service keeps retrying, at most a minute apart.
- S3 has no real folders or renames. Renaming a large folder copies every file on the server, and an empty folder disappears.
- S3 has no file locking. Don't edit the same file from two PCs at once, and don't run databases from the drive.
- A drive is private to the user who added it (and administrators) unless "Let all users of this PC use the drive" is on.

## Encryption

Tick **Encrypt files before upload** when adding a drive and choose a PuTTY private key (`.ppk`). File contents, file names and folder names are encrypted on this PC; the server only sees scrambled ones, along with file sizes and dates.

- **Back up the key file and remember its passphrase.** Without the key the files can never be read again.
- Changing the key's passphrase or comment in PuTTYgen is fine. Generating a new key is not: a drive's key can't be swapped.
- Anyone who has the private key can decrypt the files, so a key made only for this is best.
- To use the drive on another PC, add it there with the same key.
- Use an empty bucket or a new folder. Existing unencrypted files are not converted.
- Share links and web file browsers only show the scrambled files.
- The local cache on this PC is not encrypted. Use BitLocker for that.
- RSA, Ed25519, Ed448, ECDSA and DSA keys work, in `.ppk` versions 2 and 3. Pageant is not used.

The files are in rclone's standard [crypt](https://rclone.org/crypt/) format, so they can be read without this program. This prints the password for a crypt remote (leave its second password, the salt, empty):

    "C:\Program Files\S3 Drive\service\S3Drive.Service.exe" --rclone-password mykey.ppk

The password is HKDF-SHA256 over the key (see `src/Core/PuttyKey.cs`), base64url-encoded.

## Where things are

`C:\ProgramData\S3Drive`, readable only by SYSTEM and administrators:

| | |
|---|---|
| `drives.json` | Settings. Secret keys and encryption passwords are encrypted for the service account (DPAPI). |
| `cache\` | Cached files, limited per drive (10 GB by default). |
| `history\` | The last 1000 transfers of each drive, with file names. |
| `logs\` | One log per drive, also under **View log**. |

While a drive is connecting, its keys (and encryption password, lightly obscured) are briefly in a `.conf` file in the same folder. It is deleted once the drive is up.

## Build

On Windows with the .NET 10 SDK:

    powershell -ExecutionPolicy Bypass -File build.ps1

This downloads rclone, WinFsp and Inno Setup, and writes `dist\S3DriveSetup.exe`.

To run the service without installing it (WinFsp must be installed):

    $env:S3DRIVE_PIPE = 'S3Drive.Dev'
    S3Drive.Service.exe --console C:\some\folder

Start `S3Drive.exe` from a shell with the same variable.

## Layout

- `src/Core`: settings, validation, and the named-pipe protocol
- `src/Service`: the Windows service; runs one `rclone mount` per drive and supervises it
- `src/App`: the WPF window and tray icon
- `installer`: the Inno Setup script

Bundles [rclone](https://rclone.org) (MIT) and the WinFsp installer (GPLv3 with a FLOSS exception).
