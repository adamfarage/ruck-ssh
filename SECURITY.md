# Security policy

## Reporting a vulnerability

Please report security issues privately through GitHub: **Security > Report a vulnerability** on this repository. Don't open a public issue for them.

Include what you found, how to reproduce it, and the Ruck SSH version. You'll get a reply within a week.

## Supported versions

Only the latest release gets security fixes.

## How Ruck handles secrets

- Ruck never stores private keys. It uses your SSH agent (Bitwarden, 1Password or the Windows agent) through Windows' own OpenSSH.
- Saved passwords are encrypted with Windows DPAPI for your user account. They reach ssh only through OpenSSH's `SSH_ASKPASS` password prompt for that exact host, never through the terminal, and never on a connection that goes through a jump host.
- Every child process Ruck starts goes through one launch path, so no other process can pick up a session's askpass settings.
