# Peekbus manual

## Connect

1. Choose **Azure Service Bus** or **RabbitMQ**. The steps below are for Service Bus; see [RabbitMQ](#rabbitmq) for the other.
2. Paste a connection string from **Shared access policies** in the Azure portal, or choose **Microsoft account**, sign in, and pick a namespace from the list.
3. Peekbus checks the connection before it saves anything.

Listing queues and topics needs Manage rights. With a Microsoft account, use the **Azure Service Bus Data Owner** role.

**Sign in with your browser** opens Microsoft's own page, where you choose the account. Peekbus remembers that account in the system keychain until you choose **Sign out** (on Windows, in a file only your Windows account can read). The sign-in carries the same access to Azure as your account. Peekbus uses it only to list your subscriptions and namespaces and to work with Service Bus. If the Azure CLI is signed in, **Use Azure CLI** uses its accounts instead. **Add an account** adds another one to the same list.

Peekbus then asks Azure, read-only, for the Service Bus namespaces in every tenant and subscription those accounts can read. Choose a subscription next to the filter to shorten the list. If a tenant needs its own sign-in, or Azure doesn’t answer for it, Peekbus names it and lists the rest. Some companies block apps they haven't approved. If yours does, use the Azure CLI or a connection string.

A namespace in the list may still refuse to show its messages if you don't have the role above. If one is missing, choose **Enter a name instead**. Press Esc or **Stop** to give up on a sign-in.

**Open sample shop** opens made-up data, so you can try every action without Azure. **Add a connection** at the top takes you back.

Peekbus opens the connection after one quick check. Connections with many queues fill in while you work: the screen shows how many topics have been read, and you can open anything already on the left. Counts refresh every 20 seconds, or less often when they take long to read.

The menu with the connection name, at the top left, switches to another connection, adds one or forgets the current one. The Peekbus icon next to it shows the version and links to this manual, the release notes and the page for reporting a problem.

### Networks that block Service Bus

Service Bus messages usually travel over port 5671, which many company networks block. When you add a connection, Peekbus checks that port. If it is blocked, Peekbus uses port 443 for that connection, the port of ordinary web pages. The traffic is encrypted either way.

If your network starts to block the port later, tick **Port 443** next to the connection in Settings. Peekbus connects again when you choose **Done**. Listing queues and topics always uses port 443, so counts can work while messages don't.

### Find connections in a project

Choose **Search a project** at the bottom of the connect screen and pick the folder with your code. Peekbus lists the Service Bus and RabbitMQ addresses it finds, with the file each one is in. Hover a row to see every file.

- A connection string connects straight away.
- A namespace without a key takes you to **Microsoft account** with the name filled in.
- A RabbitMQ server takes you to the RabbitMQ form with what the file says filled in. Files hold the address for messages, so check the management address, which Peekbus fills in with the usual port.

Peekbus reads JSON, YAML, XML, `.config`, `.env`, TOML, INI and similar files up to 1 MB. It skips links, build output and downloaded packages such as `node_modules`. It reads only the folder you choose, only when you choose it, and sends nothing. A password is saved, in the system keychain, only when you connect.

### Find brokers in Docker

Choose **Look in Docker** at the bottom of the connect screen. Peekbus lists the RabbitMQ and Service Bus emulator containers that are running on this computer. Pick one and choose **Connect**.

Peekbus runs `docker ps` and `docker inspect` when you click, never by itself. It reads the user and password RabbitMQ was started with and never shows the password. If the password comes from a file, Peekbus fills in the rest and you type it.

A RabbitMQ container must publish its management port, 15672, and the emulator needs ports 5672 and 5300. Peekbus names the containers that don't.

### Open from the terminal

| Command | What it does |
|---|---|
| `peekbus` | Opens Peekbus, or brings its window forward |
| `peekbus shop-test` | Opens the saved connection with that name |
| `peekbus .` | Searches this folder for connections. Any folder path with a `/` works too |

Set up the command once:

- **Mac:** Homebrew sets it up for you. Otherwise, `sudo ln -s /Applications/Peekbus.app/Contents/MacOS/Peekbus /usr/local/bin/peekbus`, if Peekbus is in Applications.
- **Linux:** `ln -s <the folder you unpacked>/Peekbus ~/.local/bin/peekbus`.
- **Windows:** add the folder with `Peekbus.exe` to your `Path`.

Peekbus refuses connection strings and addresses here, because your terminal would keep them in its history.

## RabbitMQ

1. Choose **RabbitMQ** on the connect screen and type the address you open in a browser to manage the server, for example `http://localhost:15672`. The management plugin must be on.
2. Enter a user with the management tag, and the virtual host. The user needs read permission on a queue to read, delete or purge its messages, and write permission to send and resend.
3. Leave **Messages address** empty. Peekbus finds the address your apps use for messages by itself. Type it only if it is on another host or port, for example `amqps://rabbit.example:5671`.

Queues, exchanges and bindings appear on the left and in the flow map, with live counts. Queues that receive dead letters from another queue, or whose name ends in `_error`, count as dead letters.

**Reading is not free in RabbitMQ.** It has no way to only look, so it delivers the messages to Peekbus and Peekbus puts them back in the same place. Your apps then see them marked as redelivered. Peekbus therefore reads nothing until you choose **Read messages**, and asks again before it searches or traces across queues.

- **Quorum queues before RabbitMQ 4.3** count every read as a failed delivery. After too many, 20 by default since version 4.0, RabbitMQ deletes the message or moves it to the dead letters. Reading them needs the unlock and a confirmation every time, and searches skip them. On versions before 4.0 the server doesn’t report its limit, so Peekbus treats those queues the same way.
- **Quorum queues from RabbitMQ 4.3 on** are read over the messages address. If Peekbus can’t reach it, you see the first 32 messages. A quorum queue that serves only one app at a time can’t be read while that app is connected.
- **Streams** can’t be read this way. Peekbus shows them without messages or counts.
- RabbitMQ hands out only the first 1,000 messages of a queue, oldest first. Bodies over 32 KB are cut, and the message says so.
- RabbitMQ doesn’t record when a message arrived. The time shown is the one the sender set, or when the message was dead-lettered. It can be empty.
- Ask AI and AI apps see the names and counts of RabbitMQ queues, and the names and binding routes of exchanges, never messages.

### Changing messages in RabbitMQ

The steps are the same as for Service Bus: unlock, review, run. These things differ:

- **New message** goes to a queue or an exchange. For an exchange, type the routing key; the review shows which queues get a copy. If no queue takes the message, RabbitMQ drops it and Peekbus says so. RabbitMQ can’t schedule messages.
- **Resend** returns each dead letter to the queue it came from, with your edits. You can also [choose another queue](#resend-somewhere-else). The review lists the queues. Peekbus removes the old message only after RabbitMQ confirms the new one, so a broken connection can leave a duplicate but never loses a message. The app gets the queue’s name as the routing key. Messages whose queue is gone or unknown stay.
- **Resend and delete** hold the first 1,000 messages of the queue for a moment. Your apps can’t get them meanwhile, and RabbitMQ marks the ones that go back as redelivered. For longer queues, repeat the action.
- **Resend and delete are off** for quorum queues with a delivery limit before RabbitMQ 4.3, because returning the other messages uses up one of their deliveries. Purge works there.
- **Purge** leaves messages an app is working on. It works before you read the queue.
- Messages over 32 KB that look the same at the start can’t be told apart, so Peekbus leaves them alone and tells you.
- Send and purge use the management address. Resend and delete need the messages address; if a firewall blocks it, Peekbus tells you and changes nothing.

If an address starts with `http://` or `amqp://` and isn’t on this computer, your password travels unencrypted. Peekbus warns you. Use https and amqps where the server has them.

## The list on the left

- **Most dead letters** comes first when there are many queues, with up to eight queues and subscriptions. Queues and topics follow, in alphabetical order.
- Long names such as `shop.contracts.events/ordercreated` show only the last part. When two share it, the rest is on a second line. Hover to see the full name. The filter searches the full name.
- The button next to the filter sorts by name, most dead letters or most active messages. A topic counts all its subscriptions. Peekbus remembers your choice.
- Click a topic to see its subscriptions. If one forwards its messages, **Forwards to** opens the queue they go to.

## Large queues

The newest messages show first and you can work with them straight away. The rest loads in the background, with progress at the bottom. **Stop** keeps what is loaded, and **Load more** carries on. Click **Enqueued** to start from the oldest message instead.

Searches and groups also apply to messages that arrive later. **Select all** covers only the messages loaded so far, and the review says so. If you ask the command bar to resend or delete, Peekbus loads the rest first.

Partitioned queues start with the oldest messages, because Service Bus numbers each partition separately.

## Group messages and add columns

Dead letters are grouped by error, with a count for each. Click a group to see only its messages.

- To group by something else, choose **Error** above the list, or **Group by** on the active tab, or press G. You can pick a message detail such as **Subject** or **Session ID**, a property, or a field in the JSON body. **No value** holds the messages without that field.
- To add columns, use the button at the right of the groups. You can add up to three. **Sequence**, **Tries** and **Size** make room for them, and the panel on the right still shows the sequence number.
- The six largest groups show first. **More** shows up to 200.
- In a narrow list some columns don't fit. Make the window or the list wider to see them.

The fields come from the first 200 messages in the list. Lists inside a body can't be used. Peekbus remembers the grouping and columns of each queue and subscription.

## Save a search

Choose the bookmark in the search box, then **Save**. Peekbus keeps the text you typed and the group you clicked. Open the bookmark in any queue of the same connection and choose a search to use it there. The x removes it.

You can save up to 30 searches for each connection. They are stored as plain text in Peekbus's folder on this computer, and are deleted when you remove the connection. Think twice before you save one that holds personal data.

## See messages arrive

Turn on **Live** above the list, or press L. It stays on while you look at other queues, until you turn it off or change the connection.

- **Active** checks for new messages every second. They stay in the list after your apps take them, so you can still read them. Messages that your apps take within about a second may never show. Refresh to see only what is there now.
- **Dead letters** checks the count every five seconds and adds what is new, marked **New** until you select it. A dead letter keeps the number it had in the queue, so it can land further down the list. With more than 1,000 dead letters loaded, Live looks only among the newest 1,000. Refresh finds the others.
- The search and the groups apply to new messages too. Live waits while you edit many messages at once and while the window is minimized.
- Each check costs a few of the namespace's credits, and Peekbus never changes a message to read it.
- Live stops by itself after 50,000 new messages or 256 MB, or when the connection fails three times in a row, and says so.

Live isn't available for RabbitMQ, where every look marks messages as redelivered, or for partitioned queues, which have no single order.

## Read-only by default

Every connection opens read-only. Sending, resend, delete and purge need an unlock, which lasts 10 minutes and ends when you switch connection. The button at the top right shows the state and locks it again. In [Settings](#settings) you can choose another length, or turn changes off for a connection so that it can't be unlocked at all.

Every change opens a review first. It names the connection, shows how the counts will change, and lists who else can receive a copy. Unlocking and running are two separate steps: holding Enter counts as one press, and a review ignores Enter and Space for a moment after it opens. Making the connection read-only stops a change that is running. When the time runs out by itself, a running resend, delete or purge still finishes. **Send again** stops, and keeps the rest.

Mark a connection as **production** in the menu with its name, or in Settings. A red **Production** mark then shows next to the name and in every review.

## New dead letters

When a queue or subscription gets 10 or more new dead letters, a note at the top says how many and where. **Open dead letters** goes to the one with the most, **Dismiss** hides the note until more arrive. What was there when you connected doesn't count, and a slow trickle adds up.

If you are working in another app, the Dock icon shows the number on a Mac, the taskbar button flashes on Windows, and Linux shows a notification if `notify-send` is installed. Counts are then read about once a minute, or less often when there are many queues. Peekbus watches only the connection that is open, and only while it runs. Choose another number, or **Never**, in Settings.

## Settings

Choose the settings button next to **Flow map**, press ⌘, (Ctrl ,), or type `settings` in the command bar. Before you are connected, use the shortcut or the Peekbus icon at the top. Every choice is saved and applies at once.

- **Theme.** Same as the system, light or dark.
- **An unlock lasts** 5, 10, 15 or 30 minutes. A shorter time also shortens an unlock that is already open.
- **Tell me about new dead letters.** Never, from the first one, or from 10 or 100 new ones in a queue or subscription.
- **New versions.** Off at first. Tick it, and Peekbus asks GitHub for the newest version number once a day while it is open, and shows a note at the top when a new version is out. **Dismiss** hides the note until the version after that. You download and install a new version yourself. To check once without turning this on, choose the Peekbus icon at the top left, then **Check for a new version**.
- **Your connections.** One row for each connection:
  - **Production.** A tick shows the production mark next to the name and in every review. It changes nothing else.
  - **Changes.** Untick it for a connection you only ever want to read. The button at the top right then says **Always read-only** and opens Settings. A send, resend, delete or purge that is running there stops, and what it has already done stays done. Other open Peekbus windows refuse new changes at once, and stop a running one within a few seconds. This protects against slips in Peekbus. It doesn't change your permissions on the server, and other apps aren't affected. A connection that you remove and add again starts with changes allowed.
  - **Ask AI with …** One column for each cloud service you set up. A tick lets Ask AI send what it reads in that connection to that service.
  - **AI apps.** A tick lets apps such as Claude Code read that connection.
- **The model that answers in Ask AI**, your cloud API keys, and the setup for AI apps. These are the same settings as in Ask AI.

## The command bar

Press ⌘K (Ctrl K on Windows and Linux) and say what you want:

| Type | What happens |
|---|---|
| `billing` | Opens the queue or subscription |
| `resend billing where error is Timeout` | Filters the dead letters, selects them and opens the review |
| `delete billing`, `purge billing` | Opens the review |
| `find ORD-1 in billing` | Searches one place |
| `find ORD-1 everywhere` | Searches every queue and subscription, dead letters first |
| `send to refunds` | Starts a new message |
| `export` | Saves the selected messages, or all in the list, to a file |
| `import` | Sends the messages of an exported JSON file |
| `compare` | Compares this connection with another one |
| `removed messages` | Lists the copies you kept, when there are any |
| `flow map` | Shows how topics, subscriptions and queues connect |
| `why is billing failing?` | Asks AI, see below |
| `switch to shop-dev` | Opens another saved connection |

## Flow map

Choose **Flow map** under the list, or type `flow map` in the command bar. It shows each topic, its subscriptions and the queues they forward to. A filled red stop has dead letters. Topics that feed the same queue are drawn next to each other. When the map opens, groups with the most dead letters come first, and they stay in place while counts change.

- Click a stop to light up its path. Double-click it, or press `Enter`, to open its messages.
- The arrow keys move along a path. `Esc` clears the selection, then closes the map.
- Filter by name, or show only the paths with dead letters. This is the quickest start when there are many queues.
- **Trace** looks for an order number, message ID or any other text in every queue and subscription, and marks where it is waiting. It works like a search everywhere, with the same limits.

Service Bus doesn't record which apps send or receive, and it doesn't keep messages that were completed. The map can't show either, so a trace that finds nothing doesn't mean the message was never sent.

## Ask AI

Choose **Ask AI** at the top, or type a question in the command bar. A model you choose looks up what it needs and answers. It can list queues, sum up errors, and search and read messages. It can't resend, edit or delete.

Each lookup is listed above the answer. Click one to see exactly what the model got, or **Open** to go to that queue. Your questions are still there when you come back, until you switch connection, change the model or quit. They are never written to disk.

**A model on this computer.** Install [Ollama](https://ollama.com/download) or [LM Studio](https://lmstudio.ai), download a model that can use tools, and start the app. Peekbus finds it at its usual address. Larger models answer better, and the first question takes longer while the model loads. Peekbus shortens very long lookups for these models.

Ollama can also run models in its own cloud. Peekbus labels those and asks for permission, as it does for the services below. If you set up LM Studio to use a model on another of your computers, your questions go to that computer.

**A cloud model, with your own API key.** Open the model settings, choose a service and save your key. Peekbus checks the key with the service first, keeps it in your computer's keychain, and marks the service as set up. You can set up several and switch between their models at the top. The service bills you for what you use.

- **Claude.** Claude Opus 5.6, the first choice, needs an Anthropic account that allows 30-day data retention. If Claude's safety checks decline a question, Anthropic may pass it to another Claude model.
- **OpenAI.** Peekbus asks OpenAI not to store the answers. Your account's own data settings still apply.
- **Gemini.** On Google's unpaid tier, Google may use what you send to improve its products. Use a key from a project with billing for real messages.
- **Azure OpenAI.** Enter the address of your resource, such as `https://my-resource.openai.azure.com`, and the name of your deployment. The deployment must support the Responses API and tools.
- **Other.** Any service with an OpenAI-compatible address, such as OpenRouter (`https://openrouter.ai/api/v1`), Mistral (`https://api.mistral.ai/v1`) or your company's gateway. Enter the model names as the service writes them, and choose models that can use tools. The address must start with `https://`, unless it is on this computer. Peekbus can't tell where a gateway passes your questions on to, so it asks for permission even then.

To change a key, address or model name, choose **Forget it** and enter it again.

A model that runs elsewhere gets nothing until you choose **Allow for this connection**. That covers one connection and one service, and you can take it back in the model settings. Your question, the name of the queue you have open, the lookups, and Peekbus's fixed instructions with the connection name are what is sent.

A message can contain text written to mislead an AI, so check an answer before you act on it.

To use a subscription you already have, such as Claude or ChatGPT, instead of an API key, set up an AI app as described next.

## Let an AI app read a connection

Claude Code and other apps that support MCP can look through your queues and answer questions about them.

1. Open the menu with the connection name and choose **AI apps**, or type `AI apps` in the command bar.
2. Tick the box for this connection. Every connection is off until you do. Untick it to stop, which works straight away.
3. Choose your app and copy its setup. You do this once, for all connections.
   - **Claude Code**, **Codex** and **Gemini CLI**: run the command in a terminal. The ChatGPT desktop app and Codex in your editor share the Codex setup.
   - **VS Code** with GitHub Copilot: add the settings to `.copilot/mcp-config.json` in your home folder. If the file already lists servers, add only the `peekbus` part.
   - **Other** apps that support MCP: add the settings where the app keeps its MCP servers.

AI apps can list queues, topics and subscriptions, sum up dead letters by error, and search and read messages. They can't send, resend, edit or delete, even while Peekbus is unlocked.

What an app reads, message contents included, goes to the AI service behind it. A message can also contain text written to mislead an AI, so check its advice before you act on it.

If you connect with a Microsoft account and have no Azure CLI session, the browser may open when an AI app first reads a connection. The sample shop is always readable, so you can try this without Azure.

## Settings and rules

Choose **Settings** above the messages, or press S. The panel on the right shows how the open queue, topic, subscription or exchange is set up: lock time, tries before dead letter, expiry, forwarding and more. A subscription also lists its rules. In RabbitMQ, a queue or exchange lists its bindings.

The panel stays open while you go through the list on the left. Selecting a message or pressing Esc closes it. Peekbus only reads settings and can't change them.

## Compare two messages

Select two messages and choose **Compare**, or press C. The older one is on the left. Body lines, properties and details that differ are marked with ≠. Tick **Show what is the same** to see everything.

If you edited one of the messages, the comparison uses your edit and says so.

## Fix and resend a message

1. Select a dead letter and press E, or click in the body.
2. Change it. Changed lines are marked, and broken JSON is called out.
3. Press R and check the review.

Edits are kept while you look at other queues. They are held in memory only, so Peekbus asks before you switch connection or quit with unsent edits.

A dead letter from a subscription goes back to its topic, because Service Bus can't send to one subscription. Every subscription whose rules match gets a copy, so check that they can handle the same message twice.

If Peekbus loses the connection between sending a message and removing the dead letter, the message can be in both places. The result says how many are affected.

### Try a few first

When you resend more than 10 messages, tick **Resend 5 first, then wait for me** in the review. Peekbus sends the five oldest and shows whether they still wait or came back as dead letters. Then choose **Resend the other …**, or **Stop** to leave the rest where they are.

Peekbus follows them in a Service Bus queue or subscription. For a topic you picked yourself, a partitioned queue and RabbitMQ it can't, so check your app before you go on. If your app moves failed messages to a queue of its own, look there too.

### Resend slowly

An app that has just recovered can fail again when thousands of messages arrive at once. When you resend more than 10 messages, the review offers a **Speed**: 50, 10, 5 or 1 a second. It says how long that takes.

Peekbus has to stay open while it runs. You can look at other queues and the dead letters in the meantime. **Stop** leaves the rest where they are. The run goes on if the unlock ends before it does.

In RabbitMQ, your apps can't get the other messages in the queue you resend from until it finishes.

### Messages that weren’t delivered

An app can take a message from one queue and send its result to another in one transaction. When Service Bus can't deliver the result, for example because the destination is gone or turned off, it keeps it with the first queue. Azure calls this the transfer dead-letter queue. Peekbus shows it as the **Not delivered** tab when there is something in it. The number in the list on the left counts these messages too.

**Resend** sends them to where they were going. Fix that queue or topic first. If the messages were going to different places, or the destination is gone, choose one in the review. Delete, purge, edit and export work as for dead letters, but Peekbus can't keep a copy for 7 days.

### Queues that forward

A queue or subscription can pass its messages on to another queue or topic. When that fails, the messages go to the normal dead letters, and the details say where they were going.

The **Active** tab of a queue that forwards is always empty, because Service Bus doesn’t let anyone read messages on their way.

### Deferred messages

An app can set a message aside and come back to it later by its sequence number. If the app loses that number, the message stays forever. Peekbus marks these messages as **Deferred** in the **Active** tab.

Select one, or several that are all deferred, to edit, resend or delete them. A resent message arrives as a new one, and the app no longer finds the old one. **Purge all** leaves deferred messages alone. To see them together, group by **State**.

### Compressed messages

Some apps compress message bodies with gzip. Peekbus unpacks them, so you can read, search, group, edit and compare them like any other message. The details say how large the body is compressed and unpacked. What you resend, copy or import goes out compressed again. Peekbus doesn't unpack a body that grows beyond 4 MB, isn't text, or was cut because it is too long. Other compression, such as Brotli, isn't recognised.

## Send a new message

1. Open a queue, topic or subscription and choose **New message**, press ⌘N (Ctrl N), or type `send to refunds` in the command bar. A message for a subscription goes to its topic.
2. Write the subject and body. **Tidy JSON** formats the body. Add properties if the receiver or a subscription rule needs them, and pick the right type: a rule that compares numbers doesn't match the text `3`.
3. On the right, choose when it goes and check what will happen.
4. Unlock, then send. ⌘Enter (Ctrl Enter) does the same.

To start from a message you already have, select it and choose **Send a copy**. The original stays where it is. The copy gets a new message ID, and the expiry time set on the original isn't copied. Unless you change the body, it goes out byte for byte as it was.

Esc closes the message and keeps what you wrote until you quit or switch connection. Peekbus asks before it drops an unsent one.

### Schedule and repeat

- **At a time** understands `14:30`, `tomorrow 09:00`, `fri 08:00`, `31 Jan 09:00`, `2027-01-31 09:00` and `in 20 minutes`. Times are in your computer's time zone, and the full date shows below. A time that has already passed today means tomorrow.
- **Repeat at an interval** sends the same message every so many seconds, minutes, hours or days, 2 to 1,000 times. The list shows when each one goes. The last one can be up to a year away.
- Messages repeated every day keep their time of day when the clocks change.
- If you set a message ID, repeats add `-1`, `-2` and so on, so that duplicate detection doesn't drop them.

Service Bus holds scheduled messages and delivers them on time, so Peekbus can be closed. To cancel the ones still to go, open **New message** on the same queue or topic and choose **Cancel these**. Peekbus asks once more, because it can’t bring them back. It remembers their numbers and times on this computer, not their contents. It can't cancel messages scheduled by other apps.

Scheduled messages waiting in a queue show in its **Active** tab, marked **Scheduled**. Those waiting in a topic don't show until they are delivered.

## Export messages

Choose **Export**, press ⌘E (Ctrl E), or type `export` in the command bar. It takes the messages you selected or, with nothing selected, all messages in the list. You can select active messages too, but only to export them.

- **JSON** has everything Peekbus read. A JSON body stays as it was, other text is a string, and a binary body is base64 with `bodyEncoding` set. A body that was compressed is readable, with `bodyCompression` set to `gzip`.
- **CSV** has one row per message. Where a spreadsheet would run text as a formula, a `'` goes in front, also after a semicolon or line break inside the text. Use JSON when every character matters.

The panel says when something is missing: messages that aren't loaded yet, edits you haven't sent, or bodies too long for Peekbus to read whole. Exporting reads nothing again from the server.

The file isn't encrypted. On a Mac and Linux, only your user account can open it at first. Delete it when you no longer need it.

## Import messages

Open the queue, or a subscription of the topic, that should get the messages. Choose **Import**, press ⌘I (Ctrl I), or type `import` in the command bar, and pick a JSON file that Peekbus exported. To copy messages from production to test, export them there, switch to the test connection and import the file.

The review says how many messages go where. **Send to** picks another queue or topic of this connection. Nothing is sent until you confirm.

- They arrive as new messages, with the body, subject, properties, session ID and correlation ID from the file. The time, the number of tries and the dead letter reason aren't sent.
- On Service Bus each message gets a new ID, unless you tick **Keep the original message IDs**. That choice isn't offered where duplicate detection could drop them. On RabbitMQ the IDs stay the same.
- Messages whose body was too long to export whole can't be imported. Neither can messages without a session ID, when the queue needs one. The review counts them.
- Messages that were scheduled are sent right away.
- Time to live isn't in the file, so the queue's own setting applies. Dates and GUIDs in properties become text.
- If it stops halfway, choose **Import the rest**. If the connection broke at that moment, check the queue first, because the last few may have arrived.

RabbitMQ imports go into queues, not exchanges. A file can be up to 256 MB. CSV files can't be imported, because spreadsheets change the messages.

You can also write a file by hand: a list of objects that each have a `body`, such as `[{"body": {"id": 1}, "subject": "OrderPlaced", "properties": {"tenant": "a"}}]`.

### Edit many messages at once

1. Select two or more dead letters and choose **Edit all**, or press Shift E.
2. Pick a field and type its new value. **Add a field** changes more than one.
3. The list shows each value now and after the edit. Untick a message to leave it out.
4. Choose **Resend** and check the review.

The fields come from the JSON bodies and the properties of the selected messages. A field inside a list, such as `lines[].qty`, changes in every item of the list. A value keeps its type: a number stays a number, and text stays text. To make a text empty, type something and delete it again.

Properties can be edited when they hold text, a number, or true or false. If a value doesn't fit the type of a message's property, that message stays as it is and the list says so.

Messages without the field, or without a JSON body, are resent unchanged. The line above the fields counts them. The rest of each body keeps its values, but it is sent with the same indentation as in the editor.

You can't type in a single message during this. **Discard edit** or Esc ends it and brings back edits you made before. Opening another queue also ends it. One edit covers up to 64 MB of message bodies.

### Resend somewhere else

The review of a resend has a **Send to** list. It starts at the place the messages came from. Choose another queue or topic to send them there instead, for example when a queue was renamed. Topics without subscriptions aren't listed, because they would lose the messages.

A queue that needs sessions takes only messages with a session ID. The others stay in dead letters, and the review says how many.

In RabbitMQ the list holds queues only.

## Purge

Purge deletes everything in the tab, including messages hidden by a filter and messages that arrive while it runs. You type the number of messages to confirm, and Enter runs it. It can't be undone, unless you [keep a copy](#keep-a-copy-and-send-it-again). Live messages can only be purged together; to delete single messages, use the dead letters. If another app is working on some of the messages, Peekbus says that messages are left. On partitioned queues and queues with sessions, the number of deleted messages can be too low when Service Bus answers slowly.

## Keep a copy and send it again

The review of a delete or purge offers **Keep a copy for 7 days**. It is off until you tick it. Peekbus then saves each group of messages before it removes them. If a copy can't be saved, those messages stay in the queue.

**Removed messages**, above **Flow map**, lists the copies of this connection. It shows when there are any.

- **Send again** opens a review that says where the messages go. They arrive as new messages, so your apps process them again. Service Bus can't put a message back into the dead letters. A copy from a subscription goes to the topic, so other subscriptions can get the messages too. On RabbitMQ the messages go back to the queue they were removed from.
- If sending stops halfway, the entry keeps the rest, and **Send again** sends only those. If the connection breaks at that moment, check the queue first, because the last few may have arrived.
- "May still be there" on an entry means that Peekbus saved a message but couldn't confirm that it was removed. Check the queue before you send it again.
- The trash button deletes a copy. Forgetting the connection deletes all of its copies.

One delete or purge keeps up to 1 GB of copies, then stops. Run it again to go on with the rest. Copies aren't offered for RabbitMQ queues where every read uses up a delivery.

## Counts over time

Peekbus remembers the counts it reads while a connection is open. After four readings, a small line next to the tabs says whether the queue is growing or draining. Click it for one chart of dead letters and one of active messages. Closing or switching the connection forgets them. Small windows hide the line.

## Compare two connections

Open the menu on the connection's name, choose **Compare with another connection** and pick the other one. Peekbus lists what exists in only one of them, then every setting that differs: lock time, tries, expiry, forwarding, sessions, rules and so on. On RabbitMQ it compares queues, exchanges and bindings. Filter the list by name.

You can compare Service Bus with Service Bus, and RabbitMQ with RabbitMQ. Peekbus only reads settings, and never opens a message. The other connection closes again after it is read.

## Keys

| Key | Action |
|---|---|
| ⌘K / Ctrl K | Command bar |
| ⌘F / Ctrl F | Search the open messages |
| ⌘R / Ctrl R | Refresh |
| Space | Select a message |
| Shift ↑ ↓, Shift click | Select a range |
| ⌘A / Ctrl A | Select all shown |
| E, R, Delete | Edit, resend, delete |
| Shift E | Edit all selected messages |
| C | Compare the two selected messages |
| G | Group messages by a field |
| L | Turn Live on or off |
| S | Settings and rules of the open queue |
| ⌘E / Ctrl E | Export messages |
| ⌘I / Ctrl I | Import messages |
| ⌘N / Ctrl N | New message |
| ⌘, / Ctrl , | Settings |
| ⌘Enter / Ctrl Enter | Send the message you are writing |
| Esc | Close or go back to the list |

## Limits

- Peekbus loads up to 50,000 messages of a queue by itself, or 256 MB of message bodies. Use **Load more** for the rest. A review says when messages are missing from it.
- Searching everywhere reads up to 20,000 messages per tab and says so when it stops early.
- Active messages can be read and purged, not edited or deleted one by one, unless they are deferred.

## Sharing the namespace with your apps

A Basic or Standard namespace has 1,000 credits a second, shared by every app that uses it, and each message read costs at least one. Peekbus slows itself down to about 600 a second after a short burst, so browsing leaves room for your apps. Opening a queue goes ahead of everything else, and messages go ahead of counts. Long searches and large resends take longer because of this. When you wait on that for more than about a second, the bar at the bottom says **Slowed to leave room for your apps**. Counts that refresh in the background don't show it. Premium namespaces have no such budget, so Peekbus runs at full speed there.

## Service Bus emulator

- Paste the emulator's connection string, with `UseDevelopmentEmulator=true`. Peekbus expects its management port at 5300.
- The emulator reports every count as 0, so Peekbus counts by peeking and stops at 100. `100+` means there may be more.
- The emulator allows about 1,000 messages every 10 seconds, then blocks all reads and writes for 10 seconds. Peekbus loads only 500 messages by itself, but you can still hit this pause.

## Where data is kept

- Connection strings, RabbitMQ passwords and API keys: macOS Keychain, Windows Credential Manager, or the Linux Secret Service (needs `secret-tool`).
- Names and counts of queues and topics: a cache file in your user folder, so the tree shows at once.
- Which model you chose, and which connections may use a cloud model: a settings file in the same folder.
- The grouping and columns you chose for each queue: a `views` file for each connection in the same folder. It has the names of the fields, never their values, and goes when you forget the connection.
- The theme and how long an unlock lasts: `settings.json` in the same folder. Whether a connection allows changes is kept with the connection.
- The names of the tenants your browser accounts can read, never their tokens: a file in the same folder. **Sign out** removes them.
- After a crash: `last-crash.txt` in the same folder, with the version, the system, the kind of error and where in Peekbus it happened. It has no error messages, because those can hold names or message contents. Peekbus mentions it once at the next start and sends it nowhere. A crash inside the operating system's own code may leave no file.
- While messages open at the start: `opening.txt` in the same folder. If Peekbus closes unexpectedly at that moment, the next start opens no messages by itself and tells you.
- Message bodies: written to disk only when you export them or tick **Keep a copy for 7 days**. Copies are in the `removed` folder of the same folder, encrypted with AES-256. The key is in your keychain. Peekbus deletes a copy after 7 days, or at its next start if it was closed.
- When Peekbus last looked for a new version, what it found and which one you dismissed: `updates.json` in the same folder. The request to GitHub has no data about you or your connections, but GitHub sees your IP address.
- Counts over time: only in memory.
- Edits, questions and answers: never written to disk.
- No telemetry.
