# Peekbus manual

## Connect

1. Paste a connection string from **Shared access policies** in the Azure portal, or choose **Microsoft sign-in** and type the namespace.
2. Peekbus checks the connection before it saves anything.

Listing queues and topics needs Manage rights. With Microsoft sign-in, use the **Azure Service Bus Data Owner** role.

**Open sample shop** opens made-up data, so you can try every action without Azure.

## Read-only by default

Every namespace opens read-only. Resend, delete and purge need an unlock, which lasts 10 minutes and ends when you switch namespace. The button at the top right shows the state and locks it again.

Every change opens a review first. It names the namespace, shows how the counts will change, and lists who else can receive a copy. Unlocking and running are two separate steps.

## The command bar

Press ⌘K (Ctrl K on Windows and Linux) and say what you want:

| Type | What happens |
|---|---|
| `billing` | Opens the queue or subscription |
| `resend billing where error is Timeout` | Filters the dead letters, selects them and opens the review |
| `delete billing`, `purge billing` | Opens the review |
| `find ORD-1 in billing` | Searches one place |
| `find ORD-1 everywhere` | Searches every queue and subscription, dead letters first |
| `switch to shop-dev` | Opens another saved namespace |

## Fix and resend a message

1. Select a dead letter and press E, or click in the body.
2. Change it. Changed lines are marked, and broken JSON is called out.
3. Press R and check the review.

Edits are kept while you look at other queues. They are held in memory only, so Peekbus asks before you switch namespace or quit with unsent edits.

A dead letter from a subscription can only be sent to its topic. Every subscription whose rules match gets a copy, so check that they can handle the same message twice.

If Peekbus loses the connection between sending a message and removing the dead letter, the message can be in both places. The result says how many are affected.

## Purge

Purge deletes everything in the tab, including messages hidden by a filter and messages that arrive while it runs. You type the namespace and name to confirm. It can't be undone.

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
| Esc | Close or go back to the list |

## Limits

- Peekbus loads the oldest 5,000 messages of a queue by itself. Use **Load more** for the rest. A review says when messages are missing from it.
- Searching everywhere reads up to 20,000 messages per tab and says so when it stops early.
- Active messages can be read and purged, not edited or deleted one by one.

## Where data is kept

- Connection strings: macOS Keychain, Windows Credential Manager, or the Linux Secret Service (needs `secret-tool`).
- Names and counts of queues and topics: a cache file in your user folder, so the tree shows at once.
- Message bodies and edits: never written to disk.
- No telemetry.
