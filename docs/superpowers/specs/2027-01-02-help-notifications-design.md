# Help requests: sound, a badge on every page, and history

Status: approved and built 2 Jan 2027. A follow-up closed only until a next date keeps its request open.

## Why

A request for help, or the answer to it, must not be missed, and both people must be able to look back at it.

## Today

- Asking raises an alert for the person asked; answering raises one for the person who asked.
- The top bar shows an alert count, refreshed every 10 s. No pop-up and no sound for help requests.
- The answer is saved as a note on the device. There is no list of past requests.
- Nothing tells the asker when the helper fixes the device without pressing Answer.

## Approaches

1. **Build on the existing alerts and `escalations` table (picked).** Small: a floating badge, sound, a history view.
2. Windows or browser notifications. Reaches a minimised window, but each person must allow it, and it does not work the same in the desktop app and through the relay. Can be added later.
3. SMS or WhatsApp. Leaves the app and costs money. Not picked.

## Design

- **Badge**, bottom right of every page. Red: requests waiting for me. Green: answers I have not opened. It cannot be closed; red goes when the request is answered, green when I open the answer.
- **Sound:** three beeps when a request or answer arrives. While a request addressed to me is unopened it repeats every 60 s. Follows the existing Sound on/off switch. A browser plays sound only after one click on the page.
- **Pop-up** when one arrives, with View.
- **Tab title:** `(2) Help needed`.
- **Two ways to answer:** `Reply` (request stays open) and `Fixed` (closes it). Both notify the asker.
- **Closing the follow-up** of a device with an open request closes the request and notifies the asker.
- **History:** a Help page with `Waiting for me`, `I asked` and `Done`. Leads and admins also see everyone's.

## Changes needed

- One new database migration: a table of replies, and how a request ended.
- New routes, each listed in `Permissions.cs`; check `RelayRules` in `Relay.cs` so remote users get them.
- Screen code in `wwwroot/followup.js`; contract tests in `tests/Contracts/`.

## Not included

Messages when the application is closed, file or photo attachments, and chat between people not tied to a device.
