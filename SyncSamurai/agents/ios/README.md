# SyncSamurai Pro Agent for iPhone and iPad

Backs up the photo library and any folders you pick in the Files app to the SyncSamurai Pro app on your PC,
over your own network. Nothing goes through the internet or a cloud service.

## Building (needs a Mac)

Apple only allows iOS apps to be built and signed on a Mac with Xcode, so this folder holds the source.

1. On a Mac with Xcode 15 or newer: `brew install xcodegen`
2. In this folder: `xcodegen` (creates `SyncSamuraiAgent.xcodeproj`)
3. Open the project, choose your team under **Signing & Capabilities**, connect the iPhone and press **Run**.
   A free Apple ID works for your own devices (the app then needs re-installing every 7 days);
   a paid developer account allows TestFlight or ad-hoc installs.
4. Tests: **Product → Test** (or `xcodebuild test -scheme SyncSamuraiAgent -destination 'platform=iOS Simulator,name=iPhone 15'`).

## Using it

1. On the PC: SyncSamurai Pro → **Devices** → turn on device backups → **Pair a device**.
2. In the app: enter the PC's address, check that the security code matches the PC's, and type the 6-digit code.
3. Choose what to back up (the photo library is added for you), how often, and whether only on Wi-Fi / while charging.

Backups land on the PC in `<backup folder>\<this device>\<resource>\...`; photos are sorted as `Photos\2025\06\IMG_0001.HEIC`.
Live Photos send both the picture and its short video. Photos kept only in iCloud are downloaded during the backup.

## What iOS allows

- **Background backups** use iOS's background processing: iOS chooses the time (normally overnight while charging),
  and may skip days if the app hasn't been opened for a while. "Back up now" always works while the app is open.
- If iOS stops a backup early, the next one carries on where it left off (half-sent files resume).
- Only the photo library and folders you pick can be backed up. Messages, app data, settings and Health data
  aren't readable by apps; use an encrypted iTunes/Finder backup on the PC for those.

## Security

- The PC's certificate fingerprint is pinned when you pair; a different certificate is refused.
- The device token is kept in the iOS Keychain (this device only).
- Removing the device on the PC, or **Unpair** here, stops all access.
