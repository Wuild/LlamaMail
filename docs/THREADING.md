# Threading contract

LlamaMail's UI thread is reserved for Avalonia layout, input, bindings, and
short in-memory state changes. Network, credential-store, parsing, and SQLite
work must never execute directly on that thread.

## Worker boundary

`BackgroundJobRunner` is the shared application worker boundary. It:

- starts jobs on the .NET thread pool rather than Avalonia's synchronization
  context;
- bounds total concurrency so large account sets cannot exhaust the process;
- serializes jobs with the same key;
- links every job to application-shutdown cancellation;
- waits for running jobs before shared credential resources are disposed.

Current job families include:

- `account:*` for account verification, persistence, and removal;
- `imap-sync:*`, `imap-body:*`, and `imap-action:*`;
- `smtp:*`;
- `carddav:*`;
- `folders-read:*`, `messages-read:*`, and `contacts-read:*`;
- application initialization and database migration.
- `application:auto-update` for GitHub release checks, delta download, package
  verification, and preparation.

Future CalDAV work must enter through the same runner with a
`caldav:{accountId}` key. It must not be invoked directly from a view model or
code-behind.

## Returning to the UI

Awaited commands return their results to Avalonia's captured UI context before
changing observable state. Events raised by a worker are different: they must
explicitly post through `Dispatcher.UIThread`. IMAP progress currently follows
this rule.

Do not add `.Result`, `.Wait()`, or `GetAwaiter().GetResult()` to a UI event,
view model command, or window lifecycle handler.
