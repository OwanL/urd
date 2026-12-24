# Profile secret protection

By default, Urd uses Latchkey's native OS vault backend to hold a random encryption key for each
profile: Windows Credential Manager, macOS Keychain, or Linux Secret Service. An administrator
can explicitly configure [a systemd service credential](#headless-linux-system-service) for an
unbound Linux profile. There is no plaintext fallback. The profile key protects provider
credentials in SQLite, Urd's browser session-cookie sidecar, [saved sites](browser.md#saved-sites),
[saved browser logins](browser.md#saved-logins) on Linux, and new MCP credential payloads.
Windows keeps saved browser logins in Windows
Credential Manager. Authenticated MCP remains Windows-only.

This protects stored credential values, not the entire profile. Connection names, account
registration metadata, model catalogs and chat history are not encrypted by this feature.
Chromium's own profile storage and credentials incidentally present in conversations are
separate. An application running with sufficient access to the logged-in account, or to Urd's
memory, may still obtain credentials. The key is cached in memory for the running host; locking
the OS vault afterward is not a live revocation mechanism for that host.

## Startup and availability

For a running profile, check `urd status --verbose` first. Verify the target and
`credentialStorage` separately from provider setup and `mcpCredentialsSupported`.
A saved account isn't evidence that its key can be read. Trace initialization in
[ProfileSecrets](../../source/hosting/server/security/ProfileSecrets.cs), availability in
[the settings hook](../../source/ui/src/profile-secrets/useProfileSecrets.ts), and payload
protection in [Core](../../source/backend/harness/security/ProfileSecretProtector.cs).

The host holds the existing exclusive profile lease. Vault work runs outside SQLite transactions
and off the startup thread. Urd opens even if the vault is locked, missing or unavailable.
Provider setup checks credential storage before it offers provider choices. If storage needs
attention, the same setup step shows what to do first. **Continue without secure storage**
offers only providers that do not need credentials; it does not enable plaintext storage.
Settings → Providers also reports availability and offers Retry
when appropriate. A visible provider view follows pending initialization with status
reads every two seconds for up to a minute. The original attempt can succeed even after
the five-second startup check times out. Status reads do not retry the vault or extend
the deadline. The systemd repair watch is separate.

A vault error is not a request to sign in again: saved credential presence
remains distinct from availability. Authenticated queued prompts remain undispatched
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

## Headless Linux system service

On a supported systemd system service with an unbound profile, provider setup shows the setup
command and a **Copy** button if Secret Service is unavailable. Paste the command into a terminal
on the Urd host. It requires `sudo`, creates an encrypted credential for that service, and
restarts that service. Only copy it from a Urd build you trust to supply a root command, using
loopback or an SSH tunnel to a verified host. LAN HTTP clients are not offered a root command.
`sudo` authorizes the pasted command; it does not authenticate the build that supplied it. The
browser never runs the command, receives the key or asks for the administrator's password.
After the restart, check that Settings → Providers says **Credential storage: systemd service
credential.** A successful restart alone does not verify the profile's binding. With that binding,
no interactive login or unlock is needed after restarts or reboots. Providers that require no
credentials do not require this setup.

This option uses systemd 250 or newer with a regular, non-root system service in `system.slice`
and a read-only systemd runtime credential mount. Use one profile per service. It does not
change the backend of any already-bound profile, even if its original key is unavailable.
The setup is conservative about existing service configuration; conflicts or partial state
can require administrator review. It does not modify existing drop-ins, replace saved key
material, or provision a keyring. If you are trying a new build, confirm it before running the
command. A restart during a trial rolls back to the prior build and checkpoint. In that case,
select the new build again to verify setup. If the prior build has already bound the profile to
Secret Service, selecting the newer build will not change the binding.

The [provisioning script](../../source/hosting/server/security/SystemdProfileSetup.sh) uses
systemd's **host key**, not a TPM. It protects credentials in a copied profile
when the original host key is not also obtained. It does not protect against root, a compromised
service identity (including commands or builds running under that identity), or theft of a disk
or backup containing both the key material and the profile. A distinct service account is needed
if multiple services must be isolated from each other.

For restoration, preserve the original service's encrypted credential
(`/etc/urd/profile-credentials/<unit>.cred`), its systemd configuration, and the matching host
key (`/var/lib/systemd/credential.secret`) as well as the profile checkpoint. A profile backup
or an encrypted credential file alone cannot recover the key on another host. Keep the host
key separate from profile backups: it can unlock other systemd credentials on that host too.
If a bound service credential is missing or has changed, restore the original credential and
restart; Retry cannot recreate it. There is no backend switching, key export or key rotation
in this setup flow.

## Key initialization and crash ordering

The [schema migrations](../development/backend.md#storage-and-migration) add the key binding,
encrypted credential column and immutable backend identity without contacting the vault or
changing sidecars. Pre-existing native bindings stay native.

For a profile with no binding, initialization first verifies that no shared-format ciphertext
already exists. Unknown or unreadable storage blocks initialization. The host creates a fresh
random vault slot and a random 256-bit key, writes the slot once, and verifies the readback.
Only then does it durably commit the profile ID, slot ID and key fingerprint in SQLite, using
FULL synchronization in WAL mode. No ciphertext is published before that commit.

For an explicitly provisioned systemd service, Urd instead derives a distinct profile key from
the 32-byte credential with HKDF-SHA-256 using a fresh salt and a versioned profile-specific
context. It commits the chosen backend, derivation inputs and fingerprint before writing any
protected data. The same credential must reproduce that fingerprint after restart. An enrolled
profile never falls back to the native vault, and a configured service with a missing credential
will not enroll a new profile in the native vault.

A crash before native binding can leave an unused vault entry. A later attempt uses another fresh
slot; it does not overwrite or delete the abandoned entry. There is no saved pending-setup
state or special first-setup recovery screen. Once bound, a null, failed or mismatched vault
read never causes key replacement. This matters on Linux: a locked Secret Service item can
produce the same null result as a missing item.

Encrypted payloads use .NET AES-GCM with a fresh nonce, a versioned envelope and authenticated
profile/purpose context. Provider and MCP purposes also include the record identity. For
browser logins, the SHA-256 digest of the exact HTTP or HTTPS origin is both the lookup key
and part of the authenticated purpose. The digest does not hide which sites have saved logins from
someone who guesses the origins. The binding is independent of the installation path, so
ordinary upgrades and restarts reuse the same key.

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
the key or reset browser sign-ins. Older builds must not open a newer schema directly. Build
rollback restores the pre-trial checkpoint; it does not remove administrator-provisioned
systemd credentials or protect against restoring an older valid credential snapshot.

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
A separate Linux recovery check used a disposable home, private session bus and GNOME keyring.
After enrollment and encryption, a second process with no reachable bus reported `KeyUnavailable`.
A third process on a fresh bus with a restarted, unlocked keyring decrypted the original value.
The profile ID, slot, backend and fingerprint were unchanged throughout. This checks reopening,
not recovery inside a running server. Windows Credential Manager and macOS Keychain require
separate native acceptance; use disposable OS accounts, not just temporary profile directories.
