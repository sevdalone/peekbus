# Contributing to Peekbus

Peekbus works with queues that real systems depend on, so small, careful changes are the ones that get merged.

## Keep private data out

Issues and pull requests are visible to everyone. Never include connection strings, passwords, keys, namespace addresses or message contents, and check your screenshots for them too. If you can, show the problem in the sample shop, where all the data is made up.

If you shared a key by mistake, replace it first and edit the post afterwards.

## Something went wrong

[Open an issue](https://github.com/sevdalone/peekbus/issues/new) and include:

- what you did, and what you saw
- the Peekbus version, shown when you click its icon at the top of the window
- your system, and the service: Azure Service Bus, its emulator or RabbitMQ, with the RabbitMQ version
- for slowness, roughly how many queues or messages were involved
- after a crash, the contents of `last-crash.txt`. The [manual](docs/MANUAL.md#where-data-is-kept) says what is in it

If you found a way to read someone's data, get around read-only or reach a stored password, don't open an issue. Use **Report a vulnerability** on the repository's **Security** tab instead, which only the maintainer can see.

## You have an idea

Open an issue about the task you were trying to finish and where Peekbus got in the way. That helps more than a finished design.

## You want to write code

Typos and small fixes can go straight to a pull request. For anything that adds a feature, changes how a screen works or adds a package, open an issue first, so you don't spend time on something that won't fit.

The [README](README.md#build-it-yourself) has the build and test commands. You don't need an Azure account: the sample shop covers most of the app, and the integration tests start the Service Bus emulator and RabbitMQ in Docker.

Before you send it, check that:

- **It is safe.** Nothing changes a queue without an unlock and a review of what will happen. Nothing leaves the computer unless the user asked for it.
- **It is fast.** The tests include time limits. If one fails, make the code faster and leave the limit alone.
- **It is tested.** A fix comes with a test that failed before it. Test data is made up.
- **It looks right.** If a screen changed, run `scripts/screens.sh` and add the light and dark pictures to the pull request.
- **It is explained.** Update the manual and the release notes when users will notice the change.

Each folder in `src/Peekbus/Features` holds everything for one feature, so new code goes next to the code it works with. Peekbus is compiled ahead of time, so packages that rely on reflection usually won't work.

You may use AI tools. You still need to understand the change and be able to answer questions about it.

By contributing, you agree that your work is released under the [MIT license](LICENSE).
