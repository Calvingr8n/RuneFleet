# RuneFleet
A Windows application for managing and launching multiple game clients simultaneously. Features include live thumbnail previews, grouped account management, and streamlined multilogging control.

## Setup Guide
Can be used for normal accounts and jagex accounts. Video setup guides below.

### Jagex Accounts
1. Download the latest release from [here](https://github.com/Calvingr8n/RuneFleet/releases).
2. Start RuneFleet
3. Click Import
4. Run your preferred client from the Jagex Launcher until it's fully loaded
5. Stop Import

New characters go into the group _Captured_. Importing a character that is already in the list updates its saved login, for example after a password change, instead of adding it twice.

https://github.com/user-attachments/assets/c6ddaeeb-e4d2-4e85-bcf2-ae72b6b4a520

There is an [example accounts.csv file in the repository](https://github.com/Calvingr8n/RuneFleet/blob/master/RuneFleet/example_accounts.csv). It shows the different configurations on groups, profile and RuneLite scale.

### Normal Accounts
1. Download the latest release from [here](https://github.com/Calvingr8n/RuneFleet/releases).
2. Start RuneFleet
3. Click **Add Account**
4. Type the character name, pick the client (RuneLite is filled in when it's installed) and a RuneLite profile
5. Tick the groups it belongs to, or type a new group and click **Add group**
6. Save

### Editing accounts
Right-click an account to edit or delete it. Changes are saved to _accounts.csv_ next to RuneFleet, so you don't need to open the file. You can still edit the file by hand while RuneFleet is closed.


https://github.com/user-attachments/assets/dfb5941e-11c0-4287-9366-71b52b47e7b7


## Controls
Account List:
- *Click* to focus
- *Double Click* to launch
- *Right Click* to launch, focus, edit or delete an account, or add a new one
  
Live Client View:
- *Click* to focus
- *Right Click* to close
  
Scale, Topmost:
- *Click* to activate
- Scale only works with RuneLite

## Local control API

In **Settings (⚙)**, enable **Allow local control (for companion apps)**. It is off by default. RuneFleet remembers the option in `local-control.enabled` in the same folder as `RuneFleet.exe`. One RuneFleet window can listen on `\\.\pipe\RuneFleet.Control` at a time. Only local processes running as the same Windows user can connect.

Send a UTF-8 JSON object followed by a newline for each request and read one JSON line in response. Requests are limited to 4,096 characters and have a five-second timeout. The pipe accepts up to four concurrent connections, with a limit of 32 requests or 30 seconds per connection. Close the connection when finished so another caller can connect.

| Request | Successful response |
| --- | --- |
| `{"cmd":"ping"}` | `{"ok":true}` |
| `{"cmd":"listAccounts"}` | `{"ok":true,"data":[...]}` with `name`, `groups`, `client`, `running`, and `pid` when running |
| `{"cmd":"listRunning"}` | `{"ok":true,"data":[...]}` with `name` and `pid` for each live client RuneFleet tracks |
| `{"cmd":"launch","name":"My Character"}` | `{"ok":true,"data":{"status":"accepted"}}` |
| `{"cmd":"launchGroup","group":"My Group"}` | `{"ok":true,"data":{"status":"accepted"}}`. Eligible clients launch in account order using the toolbar's launch spacing. |

Errors use `{"ok":false,"error":"..."}`. The API tries an exact, case-sensitive account or group name first. With no exact match, a case-insensitive match must be unique. Multiple matches return `ambiguous group/account name`. Accounts without a display name are shown as `(no name)`. Account listings exclude credentials, sessions, character IDs, executable paths, and raw launch arguments. The API has no game input or window management commands.

Use `listRunning` to confirm that an accepted launch produced a live client. Launching an account that already has a live tracked client returns `already running`. Group launches skip accounts that are running or already being launched, and return `nothing to launch` if no eligible accounts remain. A missing client executable causes the launch request to fail.

## Disclaimer
RuneFleet is an unofficial third-party project and is not in any way affiliated with any of the games or companies it interacts with. Said games and companies are not responsible for any problems with RuneFleet nor any damage caused by using RuneFleet.

RuneFleet is NOT a game client. It starts unmodified game clients. This program does not and will not automate game input on your behalf.




