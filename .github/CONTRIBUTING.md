# Contributing to LlamaMail

Thanks for your interest in contributing to LlamaMail.

## Development setup

1. Install the .NET 10 SDK.
2. Restore the solution:

   ```shell
   dotnet restore LlamaMail.sln
   ```

3. Run the platform-appropriate Rider configuration, or build from the command
   line:

   ```shell
   dotnet build LlamaMail.sln
   ```

See [`docs/DEVELOPMENT.md`](../docs/DEVELOPMENT.md) for platform prerequisites,
packaging, and release details.

## Guidelines

- Keep pull requests focused.
- Follow the existing C# and Avalonia conventions.
- Add or update tests when behavior changes.
- Build both the Windows and portable targets when changing shared UI.
- Be respectful in discussions.

## Areas to help with

- UI and accessibility improvements
- Linux and macOS packaging
- IMAP, SMTP, CardDAV, and CalDAV reliability
- Performance and memory usage
- Documentation
