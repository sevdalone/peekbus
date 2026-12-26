<img src="src/Peekbus/Assets/Icon/peekbus.png" width="96" alt="">

# Peekbus

Peekbus is a free, open source desktop explorer for **Azure Service Bus** and **RabbitMQ**, on Windows, Mac and Linux. Read the messages in your queues, topics and subscriptions, find out why they end up in the **dead letter queue**, then edit and resend them.

![Peekbus showing the dead letters of an Azure Service Bus subscription, grouped by error, with one message open](docs/workbench.png)

## What it does

- **Find problems.** Dead letters are counted for every queue and subscription and grouped by error, or by any property or body field you choose. Search one queue, or look for an order ID in all of them. Save the searches you use often.
- **Hear about new ones.** Peekbus tells you when dead letters pile up, also while you work in another app.
- **Watch messages arrive.** Turn on **Live** and new Service Bus messages show up in the open queue by themselves.
- **See where it's heading.** A small line shows whether the open queue is growing or draining. Click it for a chart of dead letters and active messages since you connected.
- **Fix them.** Edit a dead letter and resend it, delete it, or purge the queue. You review every change before it runs.
- **Fix many at once.** Change a body field or a property in all selected messages, see every value before and after, and resend them to where they came from or to another queue. Try five first and see whether they come back, or slow it down, so an app that has just recovered isn’t flooded.
- **Reach the hidden ones.** Read gzip bodies like any other. On Service Bus, also fix messages an app deferred, and those it sent in a transaction that never arrived.
- **Compare two messages.** See which body lines, properties and details differ, side by side.
- **Look up settings and rules.** See lock time, tries, expiry, forwarding, and the rules or bindings that decide which messages arrive.
- **Undo a delete or purge.** Tick **Keep a copy for 7 days** in the review, and you can send those messages again later. The copies are encrypted and stay on your computer.
- **Export and import.** Save the messages you pick to a JSON or CSV file. Import the JSON file into another queue or topic, for example from production to test.
- **Send messages.** Write a new one or copy an old one. On Service Bus, send it now, at a set time, or repeatedly. On RabbitMQ, send it to a queue or an exchange and see which queues get it.
- **See the flow.** One map shows how messages travel: topics, subscriptions and queues on Service Bus, exchanges and queues on RabbitMQ. Trace an ID to where it is waiting.
- **Compare two connections.** See which queues, topics, subscriptions and rules are missing or set differently, for example between test and production. It only reads settings, never messages.
- **Say what you want.** Press ⌘K or Ctrl K and type `resend billing where error is Timeout`.
- **Ask AI, if you like.** Use a model on your own computer or a cloud service with your own key. Claude Code, Codex and other AI apps can read the connections you allow, through a built-in MCP server.

![Peekbus flow map of Service Bus topics, subscriptions and queues, with one path highlighted](docs/flow-map.png)

## Install

On a Mac with [Homebrew](https://brew.sh):

```sh
brew install --cask sevdalone/tap/peekbus
```

Then open Peekbus once and choose **Open Anyway** in System Settings, Privacy & Security.

Or get the file for your system from the [releases page](https://github.com/sevdalone/peekbus/releases) and unpack it. There is nothing else to install.

| System | File | First start |
|---|---|---|
| Mac with Apple silicon | `Peekbus-osx-arm64.zip` | Open Peekbus once, then choose **Open Anyway** in System Settings, Privacy & Security |
| Windows (x64, processor from about 2013 or later) | `Peekbus-win-x64.zip` | Run `Peekbus.exe`, choose **More info**, then **Run anyway** |
| Linux (x64, processor from about 2013 or later) | `Peekbus-linux-x64.tar.gz` | Run `./Peekbus` |

On Linux, Peekbus keeps passwords in the system keyring and needs `secret-tool` for that. On Ubuntu and Debian, install it with `sudo apt install libsecret-tools`.

The extra step on Mac and Windows is there because the downloads aren't signed yet. `SHA256SUMS.txt` lists their checksums.

## Connect

Choose **Open sample shop** to try everything on made-up data, without Azure. Or choose **Search a project** and pick your code: Peekbus lists the addresses in its settings files.

Running a broker in Docker? **Look in Docker** lists the RabbitMQ and Service Bus emulator containers on your computer, ready to connect. Peekbus asks Docker only when you click, and never shows a password.

### Azure Service Bus

Paste a connection string, or sign in with a Microsoft account through your browser or the Azure CLI and pick a namespace from the list. You need Manage rights, or the **Azure Service Bus Data Owner** role. If your network blocks the usual port, Peekbus uses port 443.

If your network blocks the usual Service Bus port, Peekbus uses port 443 instead.

### RabbitMQ

Enter the address of the management page, such as `http://localhost:15672`, with a user, a password and a virtual host. The management plugin must be on, and the user needs the management tag. Peekbus finds the address for messages (AMQP) by itself.

RabbitMQ works differently from Service Bus in a few ways:

- Reading marks messages as redelivered, so Peekbus asks before it reads.
- Peekbus reads, resends and deletes within the first 1,000 messages of a queue. Purge empties all of it, except messages an app is working on.
- Some quorum queues before RabbitMQ 4.3 lose messages that are read too often. Peekbus warns you before each read, and resend and delete are off there.
- RabbitMQ can't schedule messages, and streams show without their messages.

The [manual](docs/MANUAL.md) covers the rest.

### From the terminal

Set up the `peekbus` command once, as the [manual](docs/MANUAL.md#open-from-the-terminal) shows. Then:

```sh
peekbus              # open Peekbus, or bring its window forward
peekbus shop-test    # open the saved connection shop-test
peekbus .            # search this folder for connections
```

## Safety and privacy

- Every connection opens read-only. Changes need an unlock, which ends after 10 minutes. You can also turn changes off for a connection in Settings.
- Connection strings, passwords, sign-ins and API keys stay in your system's keychain. On Windows, the Microsoft sign-in is in an encrypted file that only your account can read.
- Message contents are written to disk only when you export them or tick **Keep a copy for 7 days**. Those copies are encrypted, with the key in your keychain, and deleted after 7 days. Peekbus collects no usage data.
- Peekbus looks for a new version only if you turn that on in Settings or choose **Check for a new version**. It then asks GitHub for the newest version number and sends nothing about you or your connections. GitHub sees your IP address.
- AI only reads. Nothing goes to a cloud model until you allow it for that connection. For RabbitMQ, AI sees names, counts and binding routes, never messages.

## Speed

Peekbus is a native program and doesn't need .NET installed. Every change to the code must pass speed limits, including one second to the first screen.

## Build it yourself

You need the .NET SDK version in `global.json`.

```sh
dotnet run --project src/Peekbus
dotnet publish src/Peekbus -c Release -r osx-arm64 -o artifacts/osx-arm64
scripts/bundle-macos.sh
```

The last two commands make `artifacts/Peekbus.app` on a Mac with Apple silicon. They need Apple's command line tools: `xcode-select --install`. For Windows or Linux, publish with `-r win-x64` or `-r linux-x64` on that system.

Run the tests with `dotnet run --project tests/Peekbus.UnitTests`, and the same for `Peekbus.UiTests` and `Peekbus.IntegrationTests`. The last one needs Docker. `scripts/screens.sh` renders every screen to `artifacts/screens`.

To release, set the version in `Directory.Build.props` and `src/Peekbus/app.manifest`, add it to `docs/RELEASE_NOTES.md` and push a tag named `vX.Y.Z`. After changing a package, font or icon set, run `scripts/notices.py` to renew `THIRD-PARTY-NOTICES.txt`. After changing an icon in `design/icon`, run `swift scripts/icons.swift` on a Mac.

## Get involved

Found a bug or missing something? [Open an issue](https://github.com/sevdalone/peekbus/issues/new). Leave out connection strings and message contents. To change the code, start with the [contributing guide](CONTRIBUTING.md).

## Support Peekbus

Peekbus is free. If it saves you time, you can [sponsor it on GitHub](https://github.com/sponsors/sevdalone).

## License

[MIT](LICENSE). The work of others that Peekbus includes is listed in [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt). Peekbus is not affiliated with or endorsed by Microsoft or the makers of RabbitMQ. See the [release notes](docs/RELEASE_NOTES.md) for what's new.
