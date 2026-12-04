# Contributing

Issues and pull requests are welcome.

- **Keep it light.** Ruck builds on the platform's own tools (Windows Terminal's renderer, Windows OpenSSH). Add custom code only where there's no other way.
- **One change per pull request,** with a short description of what and why.
- **The build must be clean:** `dotnet build RuckSsh.slnx -c Release -warnaserror` with 0 warnings. CI checks this, and CodeQL runs on every pull request.
- **Security issues** go through private reporting, not issues or pull requests. See [SECURITY.md](SECURITY.md).
