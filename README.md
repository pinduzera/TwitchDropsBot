# TwitchDropsBot

> [!IMPORTANT]
> **Custom build of TwitchDropsBot** (MIT License).
>
> **Added in this build:**
> - **Inventory fallback** — accounts whose `ViewerDropsDashboard` returns an empty campaigns list (while their campaigns are still visible in the Inventory) are now handled: the bot watches in-progress campaigns taken from the Inventory instead of stopping with *"NoBroadcasterOrNoCampaignLeft"*.
> - **Null-safe campaign details** — `DropCampaignDetails` returning `null` no longer breaks broadcaster selection.
> - **Game name fallback** for Inventory campaigns (proper game name in logs and UI).
> - **Auto-seeding & discovery** — the bot finds live streams of favourite games with drops enabled (game directory + `DROPS_ENABLED` filter) and starts campaigns by watching briefly, so they appear in the Inventory and can be farmed normally. Runs both when there is nothing to watch and proactively while watching, so brand new campaigns of favourite games are picked up automatically.
> - **Priority list actually works** — the leftover "custom sort" that re-sorted campaigns by end date (overriding the favourite order from the config) is removed, so the bot follows your priority list. Campaigns with no progress yet are started automatically (with a 1-hour backoff on failed attempts).
> - Includes the **watch-time fix** (PR #48) — stream segments are requested while watching, so Twitch counts watch time again.
> - **Working "Add New Account" button** — the device-code login now uses the SMARTBOX (Android TV) client id, since Twitch disabled it for the Android app client id (issue #42). Note: accounts added this way receive SMARTBOX-bound tokens — they see campaigns through the drops Inventory (handled by the Inventory fallback above); pre-existing Android-bound tokens keep the full campaign list. Polling window extended to 20 minutes.
>
> **Ready-to-use Windows build**: [Releases](https://github.com/ImEnrok/TwitchDropsBot/releases). The archive also includes `Add-TwitchAccount.cmd` — a standalone helper for the same device-flow login (useful without opening the app).

This project is inspired by [TwitchDropsMiner](https://github.com/DevilXD/TwitchDropsMiner/). I used it on Linux but faced several compatibility issues, so I decided to create my own solution.

The main goal of this project is to help users claim their Twitch and Kick drops when they are unable to watch streams. For example, in Europe, some drops are hard to get because they require watching American streams late at night (e.g., Rust).

> [!WARNING]  
> This bot is still a work in progress. Sometimes it may fail to collect drops due to frequent updates to Twitch's backend.

## Features
- [x] Support for Twitch and Kick **Campaigns** (Rust) and Twitch **Reward Campaigns** (Minecraft items)
- [x] Manage multiple Twitch and Kick accounts
- [x] Priority list
- [x] Discord Webhook support
- [x] Easy GQL updates using [Postman](https://www.postman.com/) _(see the Postman section)_

### GUI Version (Only for Twitch)

- [x] Tray icon
- [x] Manage your priority list
- [x] Inventory section showing your inventory and current campaigns
- [x] Button to add new accounts

### Console Version

- [x] Fully functional!
- [x] Add account feature (start the console with the parameter `--add-account`)

## Getting Started

### Docker

A docker image is available to pull if you want

docker compose example :
```yml
services:
  twitchdropsbot:
    container_name: TwitchDropsBot
    image: ghcr.io/imenrok/twitchdropsbot:latest
    volumes:
      - ./config:/app/Configuration
      - ./logs:/app/logs
    environment:
      - ADD_ACCOUNT=false
      - INSIDE_DOCKER=true
    restart: unless-stopped
```

Add your first account (the container needs an interactive terminal):
```bash
docker compose run --rm twitchdropsbot
```

If you encounter any issue like `Access to the path '/app/Configuration/config.json' is denied.` or an empty logs folder, check the permissions of each volume.

Then start the service in the background:
```bash
docker compose up -d
```

#### Build your own image

The repository ships a root `Dockerfile` and a `docker-compose.yml` that build
the Console version from source.

```bash
docker compose build
```

Add your first account (the container needs an interactive terminal):
```bash
docker compose run --rm twitchdropsbot --add-account
```
or, equivalently:
```bash
ADD_ACCOUNT=true docker compose run --rm twitchdropsbot
```

Then start the service in the background:
```bash
docker compose up -d
```

Logs are available with `docker compose logs -f` and in `./logs`.

The container runs as the non-root user `1654`, which owns `./config` and
`./logs`. If your host user needs to edit `config.json` directly, fix the host
ownership once:

```bash
sudo chown -R 1654:1654 config logs
```

`chromium` is installed in the image and selected through
`PUPPETEER_EXECUTABLE_PATH`, so no browser is downloaded at runtime.

### Compiled Version

Whenever a new version is ready, it is published on the [Releases](https://github.com/ImEnrok/TwitchDropsBot/releases) page.

#### Installing msquic

Msquic is needed to run the app since Kick need HTTP version 3.0 to work. 

Installation example for debian 12:
```bash
sudo apt update && sudo apt install -y curl gnupg apt-transport-https ca-certificates && \
curl -sSL https://packages.microsoft.com/config/debian/12/packages-microsoft-prod.deb -o packages-microsoft-prod.deb && \
sudo dpkg -i packages-microsoft-prod.deb && rm packages-microsoft-prod.deb && \
sudo apt update && sudo apt install -y libmsquic
```
see [here](https://learn.microsoft.com/en-us/linux/packages) if you want more information about linux packages

#### Usage

1. Download the bot.
2. Launch the bot.
3. Log in.
4. Close the bot.
5. Update the config file.
6. Relaunch the bot.
7. You're done!

#### Updates

1. Download the bot.
2. Copy and paste your config file.
3. You're done!

## Postman

Twitch frequently changes the hashes for GQL operations used by the bot.  
I’ve created a Postman collection that contains all the required GQL requests.  
If the bot stops working, you can replace the hashes using this collection.  
Once updated, simply export your collection and replace the old one.

> [!NOTE]  
> The updated collection must have the same name as the original one.

## Contributing

This app was built using [Visual Studio](https://visualstudio.microsoft.com) and [Rider](https://www.jetbrains.com/rider/).
We welcome contributions! To contribute, follow these steps:

1. Fork the repository.
2. Create a new branch: `git checkout -b feature/YourFeature`.
3. Commit your changes: `git commit -am 'Add some feature'`.
4. Push the branch: `git push origin feature/YourFeature`.
5. Open a pull request.

## License

This project is licensed under the MIT License. See the [LICENSE](LICENSE.txt) file for details.

> **Disclaimer**
> This project is provided for educational purposes and personal use only. Use it at your own risk. By using this project, you acknowledge that you have been warned. The author cannot be held responsible for any suspension, limitation, or banning of your accounts. Issues related to account limitations, suspensions, or bans will not be considered. Any use for automated farming or bot farms is strictly discouraged.