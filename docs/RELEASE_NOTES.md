# Release notes

## 0.12.2 (2026-12-26)

- Resend and delete no longer say that Service Bus messages had already gone when they are only locked for a moment. Peekbus waits up to a minute for them, and says so when it can’t reach them.

## 0.12.1 (2026-12-26)

- Resending slowly from Service Bus no longer leaves some messages in the dead letters after sending them. This could happen on a queue with a short lock, and the result said how many. Peekbus now puts a message back when its lock is about to end, and removes sent messages that are still there at the end.
- When a sent message can’t be removed, the result counts it once instead of twice.
- A slow resend keeps the speed you chose on slower networks.

## 0.12.0 (2026-12-26)

- Try a few first: tick **Resend 5 first, then wait for me** in the review. Peekbus shows whether they come back as dead letters before you send the rest.
- Resend slowly: choose a **Speed** in the review, from 1 to 50 messages a second, so an app that has just recovered isn’t flooded.

## 0.11.0 (2026-12-26)

- Works where the network blocks Service Bus's usual port, as many company networks do. Peekbus notices the block when you add a connection and uses port 443 instead. You can also tick **Port 443** for a connection in Settings.
- Reads bodies that were compressed with gzip. Search, group, edit and compare them like any other. A message you edit and resend goes out compressed again.
- **Edit all** also changes properties, and fields inside lists, such as `lines[].qty`.
- Save a search: the bookmark in the search box keeps the text and the group you chose, for every queue of the connection.
- Messages an app sent in a transaction and Service Bus couldn’t deliver have their own tab, **Not delivered**. Azure calls them transfer dead letters. Read them, then send them to where they were going, or delete them.
- Dead letters from a failed forward say where they were going, and are grouped by error without the tracking ID that made each one look different.
- Deferred messages are marked in the **Active** tab, and you can edit, resend or delete them there.
- Fixed: with the emulator, one queue that forwards stopped the whole list from loading.

## 0.10.1 (2026-12-25)

- Linux: you can remove a connection again when its password is already gone from the system keyring. Before, Peekbus said the keyring refused the request, and the connection stayed.

## 0.10.0 (2026-12-25)

- Live: turn on **Live** above the list, or press L, and new messages show up as they arrive, without a refresh. The list keeps your place, your selection and your search. For Service Bus queues and subscriptions.
- Group messages by any field, not only by error: choose **Error** or **Group by** above the list, or press G, and pick a message detail, a property or a field in the JSON body.
- Add up to three of those fields as columns with the button at the right of the groups. Peekbus remembers the grouping and columns of each queue.

## 0.9.0 (2026-12-25)

- Import messages: choose **Import** above the messages and pick a JSON file that Peekbus exported. The review shows where the messages go and which ones can't be imported. If it stops halfway, **Import the rest** sends only what is missing.
- JSON exports now list which RabbitMQ properties the server added, under `brokerProperties`, and keep nested headers as JSON.
- Peekbus can tell you when a new version is out. This is off until you turn it on under **New versions** in Settings. To check once, choose the Peekbus icon, then **Check for a new version**.

## 0.8.0 (2026-12-25)

- Edit many messages at once: select dead letters, choose **Edit all**, pick a field and type its new value. The list shows every value before and after, and nothing changes until you resend.
- Resend to another queue or topic: the review has a **Send to** list. It shows what arrives there, and warns when messages can't go.
- Compare two messages: select two and choose **Compare**. Body lines, properties and details stand side by side, and only the differences show at first.
- Settings and rules: choose **Settings** above the messages to see how a queue, topic, subscription or exchange is set up, with its rules or bindings. Peekbus only reads them.

## 0.7.2 (2026-12-25)

- Purge counts every deleted message when Service Bus answers slowly. Before, it could say 100 when it had deleted 150. On partitioned queues and queues with sessions, the number can still be too low.
- Updated Microsoft's Service Bus message library to 2.7.5.

## 0.7.1 (2026-12-25)

- Built with .NET 11. PCs with a processor from before about 2013 are no longer supported.

This version also fixes what a full security audit found. We recommend that everyone updates.

- Holding Enter, or pressing it twice, no longer runs a change right after its review opens. One long press can no longer unlock and run.
- A review no longer opens over a message you started writing, and an old question can no longer end a running change.
- If the connection drops during a resend, delete or purge, the result says how many messages are done and how many you should check. Before, it could say that nothing had happened.
- **Stop** lets the messages already on their way finish, so they aren't left in both places. Making the connection read-only stops a running change.
- Reviews name where forwarded messages end up, list every queue that RabbitMQ messages go back to, and show hidden characters in names.
- Cancelling scheduled messages asks first.
- Peekbus warns about every RabbitMQ messages address without encryption, and sends your Microsoft sign-in only to Azure Service Bus addresses.
- Stricter checks on Peekbus's own files, on programs it starts, and on answers from servers.
- CSV exports also protect spreadsheets that split columns at semicolons.
- If Peekbus closes unexpectedly while it opens messages, the next start doesn't open any by itself.
- RabbitMQ connections with an unusual port show it in their name.

## 0.7.0 (2026-12-25)

- Undo a delete or purge: tick **Keep a copy for 7 days** in the review, and send the messages again from **Removed messages**. The copies are encrypted, stay on your computer and are deleted after 7 days.
- Counts over time: a small line next to the tabs shows whether a queue is growing or draining. Click it for charts since you connected.
- Compare two connections: see which queues, topics, subscriptions, rules, exchanges and bindings are missing or set differently.
- Look in Docker: list the RabbitMQ and Service Bus emulator containers running on your computer, and connect to one.
- Open Peekbus from the terminal: `peekbus`, `peekbus shop-test` or `peekbus .`. Starting Peekbus while it is open now brings its window forward instead of opening a second one.
- Faster with a lot of data: selecting thousands of messages with Shift no longer freezes the window, and counts over time and Compare use much less memory on big connections.
- **Support Peekbus** in About opens the sponsor page in your browser.
- The downloads now include the licenses of the fonts, icons and packages that Peekbus uses.
- In small windows, the message search box no longer touches the edge of its column.
- The app says "connection" wherever it means both Service Bus and RabbitMQ, and "namespace" only for Service Bus.

## 0.6.0 (2026-12-24)

- A clearer connect screen: choose Azure Service Bus or RabbitMQ, then how to connect. The choices and buttons stay in place when you switch, and finding connections in a project has its own button.
- Export messages to a JSON or CSV file: the ones you select, or all in the list. Active messages can now be selected for this too.
- If Peekbus closes because of an error, it keeps an error file on your computer and tells you at the next start. The file has no message contents and is sent nowhere.

## 0.5.0 (2026-12-24)

- Find connections in a project: choose the folder with your code, and Peekbus lists the Service Bus and RabbitMQ addresses in its settings files. It reads them on your computer and never shows a password.
- Mark a connection as production. The word shows next to its name and again in the review before you send, resend, delete or purge.
- Peekbus tells you when dead letters pile up in the open connection, also while you work in another app. Choose from how many in Settings, or turn it off.

## 0.4.0 (2026-12-24)

- A settings page: theme, how long an unlock lasts, AI, and what each connection allows. Open it with the button next to Flow map, ⌘, or Ctrl , or by typing `settings` in the command bar.
- Turn changes off for a connection, and Peekbus can't be unlocked there.
- Confirm a purge with the number of messages instead of the full name. You can unlock first and type after.
- A live message now says why it can't be deleted on its own.

## 0.3.0 (2026-12-24)

- RabbitMQ: send a message to a queue or an exchange, with a routing key and headers. The review shows which queues get it, and Peekbus says so when none does.
- RabbitMQ: resend dead letters to the queue they came from, with edits, delete the messages you pick, and purge a queue.
- RabbitMQ: quorum queues from version 4.3 on show their first 1,000 messages without using up deliveries.

Fixes

- A command that needs messages from RabbitMQ, such as resend, now continues after you choose Read messages.
- When a change fails before it starts, the result says that nothing was changed.
- The buttons at the top and above the messages fit in the smallest window.
- Reading a quorum queue on RabbitMQ 4.3 or later could still use up deliveries of the messages after the first 33. A queue read 20 times could lose them. 0.2.0 has this problem.

## 0.2.0 (2026-12-24)

- Connect to RabbitMQ and browse its queues, exchanges and bindings with live counts, in the list and on the flow map.
- Read and search RabbitMQ messages, with the reason and origin of dead letters. Peekbus asks first, because RabbitMQ marks what it reads as redelivered.
- Older RabbitMQ servers can drop quorum queue messages that are read too often. Peekbus warns you and needs an unlock before each read there, also when it can’t tell whether the server has a limit.

Security

- Peekbus no longer starts a program called `secret-tool` or `az` that happens to be in the folder it was started from. On Linux, a prepared project folder could use this to run code and receive a stored secret when an AI app started Peekbus there. 0.1.0 has this problem.
- Passwords and keys for a server on this computer never go through a proxy.
- A connection string that turns encryption off is refused, unless it is for the emulator.
- Turning off AI access, or a cloud model’s permission, also stops answers already on their way, in every open window.
- Very large or broken answers from a RabbitMQ server or an AI model are stopped and explained.

Fixes

- Searching a large namespace keeps at most 64 unused readers open, so it no longer runs into the server’s limit.
- Switching between namespaces and panels no longer leaves memory behind.

## 0.1.0 (2026-12-24)

The first release. The downloads aren’t signed yet, so your computer warns you the first time. On a Mac, open Peekbus once, then choose **Open Anyway** in System Settings, Privacy & Security. On Windows, choose **More info**, then **Run anyway**.

- Connect with a connection string or Microsoft sign-in. The connection is tested before it is saved.
- Microsoft sign-in lists your Service Bus namespaces, so you can pick one instead of typing its name.
- Large namespaces open at once and fill in while you work.
- Queues open with fewer round trips, and ahead of counts and other background work.
- Large queues show their newest messages at once and load the rest in the background.
- Sort queues and topics by name, dead letters or active messages.
- Long names show their last part first, and the queues with the most dead letters come first.
- Topics list their subscriptions and where those forward to.
- Browse queues, topics and subscriptions with live counts.
- Peek active and dead-lettered messages, filter by error, and search bodies, IDs and properties.
- Search one ID across the whole namespace.
- Edit a dead letter and resend it, with a before and after view.
- Write a new message to a queue or topic, or send a copy of an existing one, with typed properties and JSON checking.
- Send now, at a time you type such as `tomorrow 09:00`, or repeatedly at an interval. Service Bus delivers scheduled messages even when Peekbus is closed, and you can cancel the ones still to go.
- Microsoft sign-in opens your browser or uses the Azure CLI, whichever you choose. Browser sign-ins are remembered until you sign out.
- Namespaces from every account, tenant and subscription appear in one list, with a subscription picker.
- Resend works on partitioned queues and subscriptions, and purge works on queues that use sessions.
- Purge finishes as soon as the queue is empty, and tells you when messages are left because another app is working on them.
- Forgetting a namespace also removes its queue names from this computer, even while counts are refreshing.
- Resend, delete and purge behind a read-only lock and a review of what will happen.
- Reads and changes are paced on Basic and Standard namespaces, so Peekbus doesn’t slow down your apps.
- Works with the Service Bus emulator, including message counts, which the emulator doesn’t report.
- Command bar for doing all of this from the keyboard.
- About panel behind the icon at the top left, with the version, manual and release notes.
- The bar at the bottom says when Peekbus slows down to leave room for your other apps.
- Flow map: topics, subscriptions and the queues they forward to on one screen, with dead letters marked. Trace an order or message ID to where it is waiting.
- Ask AI: questions about your queues and messages in plain words, answered by a model on your computer (Ollama or LM Studio) or by Claude, OpenAI, Gemini, Azure OpenAI or any OpenAI-compatible service with your own API key. Read-only, shows every lookup, and nothing goes to a cloud model until you allow it for that namespace.
- AI apps such as Claude Code, Codex, Gemini CLI and GitHub Copilot in VS Code can read the namespaces you allow, through a built-in MCP server. Off until you turn it on, and read-only.
- Light and dark themes.
- Sample data for trying it without Azure.
