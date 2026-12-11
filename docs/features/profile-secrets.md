# Profile secret protection

Urd uses Latchkey's native OS vault backend to hold a random encryption key for each profile:
Windows Credential Manager, macOS Keychain, or Linux Secret Service. There is no file-backend
or plaintext fallback. The profile key protects provider credentials in SQLite, Urd's browser
session-cookie sidecar, and new MCP credential payloads. Authenticated MCP and saved browser
password filling retain their existing Windows-only scope.

This protects stored credential values, not the entire profile. Connection names, account
registration metadata, model catalogs and chat history are not encrypted by this feature.
Chromium's own profile storage and credentials incidentally present in conversations are
separate. An application running with sufficient access to the logged-in account, or to Urd's
memory, may still obtain credentials. The key is cached in memory for the running host; locking
the OS vault afterward is not a live revocation mechanism for that host.

## Startup and availability

The host holds the existing exclusive profile lease. Vault work runs outside SQLite transactions
and off the startup thread. Urd opens even if the vault is locked, missing or unavailable.
Settings → Providers reports credential-storage availability and offers Retry. Existing saved
credential presence remains distinct from availability: a vault error is not a request to sign
in again. No-auth providers remain usable. Authenticated queued prompts remain undispatched
while the shared protector is unavailable and can resume once initialization succeeds.

The agent browser cannot launch until its saved session-cookie file has been read and, when
protected, authenticated. An unreadable file or a failed cookie restoration cannot be replaced
by an empty session at shutdown. Cookie values and native vault diagnostics are not included
in the availability errors.

Linux requires GLib, libsecret (`libsecret-1.so.0`) and a Secret Service provider reachable on
the user's session D-Bus. A desktop keyring is not guaranteed on a headless host. Missing system
components leave credential-dependent features unavailable; installing the managed package
alone does not provide a Linux keyring. macOS and desktop keyring operations may prompt for
access or unlocking.

## Key initialization and crash ordering

Schema 71 adds the profile-key binding and a separate encrypted provider-credential column.
The schema migration is SQL-only; it does not contact the vault or change sidecar files.

For a profile with no binding, initialization first verifies that no shared-format ciphertext
already exists. Unknown or unreadable storage blocks initialization. The host creates a fresh
random vault slot and a random 256-bit key, writes the slot once, and verifies the readback.
Only then does it durably commit the profile ID, slot ID and key fingerprint in SQLite, using
FULL synchronization in WAL mode. No ciphertext is published before that commit.

A crash before binding can leave an unused vault entry. A later attempt uses another fresh
slot; it does not overwrite or delete the abandoned entry. There is no saved pending-setup
state or special first-setup recovery screen. Once bound, a null, failed or mismatched vault
read never causes key replacement. This matters on Linux: a locked Secret Service item can
produce the same null result as a missing item.

Encrypted payloads use .NET AES-GCM with a fresh nonce, a versioned envelope and authenticated
profile/purpose context. Provider and MCP purposes also include the record identity. The
binding is independent of the installation path, so ordinary upgrades and restarts reuse the
same key.

## Migration and recovery limits

After binding, provider migration encrypts and clears the legacy credential JSON in one
transaction. Registration, configuration generations and credential-version fences are
preserved. Normal credential access never falls back to reading that legacy JSON.

The cookie sidecar keeps its existing filename and owner-only atomic replacement. Startup
validates and durably replaces legacy JSON with encrypted data before enabling credential-dependent
features, then durably records its one-way format cutover. An interrupted cutover can safely retry an already-encrypted
file. After cutover, plaintext is rejected rather than silently accepted as another migration.
Subsequent saves, including an empty cookie list after sign-out, are encrypted. Cookie payloads
are bounded consistently to 16 MiB before encryption; oversized or unreadable files are preserved
and reported as unavailable rather than discarded. A failed cookie save keeps the last successfully
saved snapshot and logs a value-free warning; recent cookie changes, including local sign-outs,
may not survive that failure. This is not a guarantee of sign-out persistence after a disk error
or browser crash.

MCP migration reads the original Windows DPAPI-backed Data Protection key ring without creating
new legacy keys. Both credential fields are rewrapped before use and saved together with a
compare-and-swap check. The old ring is retained; failed migration leaves the saved original
payloads intact.

If the vault is unavailable, old plaintext provider records remain untouched until migration
can succeed. Migration does not retroactively encrypt old backups or guarantee removal of
plaintext from filesystem snapshots, SQLite free pages, old WAL contents or storage media.
Keep profile copies and backups private even after migration.

A build rollback or backup restore must keep `urd.sqlite` and
`playwright-profile.cookies.json` at the same checkpoint, including prior sidecar absence.
Capture and restore that pair only after the old host drains and while holding the exclusive
profile lease. Restoring SQLite alone across the initial cutover can discard the key binding
while leaving encrypted cookies behind; initialization must refuse that mismatch, not replace
the key or reset browser sign-ins.

Copying the database or profile alone does not transfer its vault key to another OS account or
machine. Restoring protected credentials requires the original key as well as the profile.
Losing that key leaves protected credentials unreadable. Retry is not key recovery, and clearing
a provider does not recreate the profile key. Without the original key, access requires an
explicit recovery procedure or a newly initialized profile and fresh sign-ins. This change does
not provide a key export/import or reset tool. It never deletes chats, settings or the Chromium
profile in response to a vault failure.

## Verification scope

Default automated tests use owned temporary profiles and synthetic protectors or vaults, never
the user's vault. Native Linux acceptance was separately exercised with Latchkey 0.1.0, a
private D-Bus session and a temporary GNOME keyring: byte round-trip, a separate application
process reading the same key, locked-item null behavior, and unavailable-service failures.
This was not a keyring-daemon restart test. Windows Credential Manager and macOS Keychain
runtime acceptance require their respective operating systems; Linux and fake-vault tests do
not establish those platform results.
