# Electron-to-Avalonia migration notes

## UI contract

The native shell preserves the recognizable LlamaMail structure:

1. A narrow module rail for mail, contacts, calendar, and settings.
2. An account/folder sidebar with the prominent Compose action.
3. A work area containing mailbox search, message list, reader, or contacts.
4. A compact synchronization/status strip.

Windows use standard platform decorations. The previous custom Electron
titlebar is not reproduced.

## Data flow

```text
Native Avalonia UI
        |
        v
MainViewModel
   |        |             |
   v        v             v
Accounts  MailSync     ContactSync
   |        |             |
   +--------+-------------+
            |
            v
         SQLite

Passwords/app passwords -> platform credential store
Mail/folder transport    -> IMAP via MailKit
Account verification     -> IMAP + SMTP via MailKit
Contact transport        -> CardDAV via HttpClient
```

The SQLite cache is the source for displayed folders, message lists, downloaded
bodies, attachments, and contacts. Network services update that cache; the UI
does not bind directly to remote protocol objects.

## Next slices

1. OAuth account onboarding and token refresh.
2. Account settings, update, and remove UI.
3. Background and scheduled synchronization.
4. Draft persistence, attachments, signatures, and sent-message reconciliation.
5. Native rich-text editing and HTML serialization.
6. Remaining mail actions such as arbitrary folder moves, junk handling,
   flagging, tags, bulk selection, and source display.
