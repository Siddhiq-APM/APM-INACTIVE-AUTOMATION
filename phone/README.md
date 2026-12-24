# APM IA Phone (SMS commands)

A small private Android app. It sends the SMS commands a team lead queues on the follow-up card, from this phone's own SIM, and brings the device's answer back. It is installed by hand (not from the Play Store) on one company phone.

**Status: the source is written but has not been built or run.** Open this folder in Android Studio, build, and run the unit tests in `app/src/test`.

## Set up
1. Install the app. Allow SMS and notifications when asked.
2. On the PC: Settings > Commands > SMS phone > Make a pairing code (works once, 10 minutes). The relay address and its fingerprint are on Settings > Remote viewer.
3. In the app: type the relay address, the fingerprint and the code, press Pair, then Start.
4. On the phone: turn off battery saving for this app, or Android may stop it.

## Rules the phone keeps
- It asks the server for a job every 15 seconds and sends one at a time.
- It re-checks every job: one word with no spaces (only the fixed start of a firmware command, SET FOTA or SET MOTA, has one), at most 160 characters, never a reset-type command. Firmware commands carry the FTP login, which travels by SMS in clear text, so use a FTP login that only the firmware server needs.
- It waits up to 90 seconds for the device's SMS answer and reports it. The command text and numbers are never written to a file or log on the phone.
