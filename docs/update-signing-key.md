# Update signing key: generate, store, pin, rotate

**IITA Internal Use.**

The update signing key is an ECDSA P-256 key pair. The release job signs `latest.json` with the **private** key and
publishes `latest.json.sig`. The Updater and the Tray verify it with the **public** key pinned in the code, and reject
any manifest that doesn't verify. Details of the update flow are in [silent-auto-updater.md](silent-auto-updater.md).

**Current state:** one production public key is already pinned in `UpdateSigningKeys.PinnedPublicKeys` (`src/Shared/Updates/ManifestSignatureVerifier.cs`), `UPDATE_SIGNING_KEY` is read by the `release-signing` environment, and signing is mandatory in `release.yml` and `publish-s3.yml`. No second ("next") key is pinned yet, so section 8 is still to be done. Sections 2 to 6 are the procedure for generating and pinning a key, kept for rotation or recovery.

| | Private key | Public key |
|---|---|---|
| File | `update-signing.pem` | `update-signing.pub.der` (and the base64 of it) |
| Lives in | GitHub secret `UPDATE_SIGNING_KEY` and an offline backup held by IITA IT | `UpdateSigningKeys.PinnedPublicKeys` in the source |
| Secret? | **Yes. Never commit, paste into chat, e-mail or log it** | No |

## 1. Prerequisites

- OpenSSL 3.x. Git for Windows ships one: `& "C:\Program Files\Git\usr\bin\openssl.exe" version` (or add that folder to `PATH`).
- A trusted machine, ideally offline. Generate the key once, not in CI and not on a shared server.
- Decide who holds the offline backup (IITA IT) before you start.

## 2. Generate the key pair

Work in a new, empty folder that is **not** inside the repository.

```powershell
mkdir $env:USERPROFILE\feesyncer-signing
cd $env:USERPROFILE\feesyncer-signing
```

Private key (P-256, PEM):

```powershell
openssl ecparam -name prime256v1 -genkey -noout -out update-signing.pem
```

Public key as DER (what the code pins) and as PEM (for manual checks):

```powershell
openssl pkey -in update-signing.pem -pubout -outform DER -out update-signing.pub.der
openssl pkey -in update-signing.pem -pubout -out update-signing.pub.pem
```

The value to pin is the base64 of the DER file:

```powershell
[Convert]::ToBase64String([IO.File]::ReadAllBytes("update-signing.pub.der"))
```

It is one line starting with `MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE`. Copy it.

## 3. Prove the pair works

```powershell
'{"test":true}' | Set-Content -NoNewline test.json
openssl dgst -sha256 -sign update-signing.pem -out test.sig test.json
openssl dgst -sha256 -verify update-signing.pub.pem -signature test.sig test.json
```

Expected output: `Verified OK`. Delete `test.json` and `test.sig` afterwards.

## 4. Back up the private key (before anything else)

1. Make an encrypted copy for IITA IT: `openssl pkcs8 -topk8 -v2 aes-256-cbc -in update-signing.pem -out update-signing.backup.pem`
   (it asks for a passphrase; IITA IT stores the passphrase separately from the file).
2. Hand `update-signing.backup.pem` to IITA IT for offline storage (not e-mail or chat).
3. Ask them to confirm they can open it: `openssl pkey -in update-signing.backup.pem -noout -check`.

If the key is lost, no release can be signed again and installed copies will not accept updates signed by a new key
until they are reinstalled by hand. Do not skip this step.

## 5. Store the private key in GitHub

The release workflow reads the secret `UPDATE_SIGNING_KEY` (`.github/workflows/release.yml`) and expects the full PEM
text, including the `-----BEGIN` and `-----END` lines. The CI script does not support a passphrase, so the secret is
the unencrypted `update-signing.pem`.

Recommended: a protected environment so signing needs a reviewer's approval.

1. Repository **Settings > Environments > New environment**, name it `release-signing`.
2. Add **Required reviewers** (at least two people), and restrict it to the `develop` and `main` branches. Release and Publish S3 both use this environment; if releases are also started by pushing a version tag, allow tags in that deployment rule too.
3. Add the secret to that environment:

```powershell
Get-Content -Raw update-signing.pem | gh secret set UPDATE_SIGNING_KEY --env release-signing --repo masgeek/sms-notification-service
```

4. The signing job in `release.yml` already declares `environment: release-signing`, so it picks the secret up from
   there (and waits for the required reviewers). A repository-level secret also works:

```powershell
Get-Content -Raw update-signing.pem | gh secret set UPDATE_SIGNING_KEY --repo masgeek/sms-notification-service
```

### What CI enforces

Signing is mandatory. During a release, and when the manual Publish S3 workflow republishes a manifest, `finalize-manifest.sh`:

1. fails if `UPDATE_SIGNING_KEY` is not set;
2. signs `latest.json` and checks the signature against the key's own public half;
3. runs `verify-pinned-signature.sh`, which fails unless the signature also verifies against a key pinned in
   `UpdateSigningKeys.PinnedPublicKeys`. A secret that does not match the pinned key therefore can't ship.

Because of this, **the first signed release needs the key, the secret and the pin to exist together**. To publish a
release before that (for example the release that introduces the pin), set the repository variable
`UPDATE_SIGNING_REQUIRED` to `false` for that one run and delete it afterwards:

```powershell
gh variable set UPDATE_SIGNING_REQUIRED --body false --repo masgeek/sms-notification-service
gh variable delete UPDATE_SIGNING_REQUIRED --repo masgeek/sms-notification-service
```

Then remove the local copy of the private key from the working machine (keep only the IITA IT backup):

```powershell
Remove-Item update-signing.pem, update-signing.backup.pem
```

## 6. Pin the public key in the code

Edit `src/Shared/Updates/ManifestSignatureVerifier.cs`:

```csharp
public static class UpdateSigningKeys
{
    public static IReadOnlyList<string> PinnedPublicKeys { get; } =
    [
        "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE...paste the base64 here...",
    ];
}
```

Only public keys go in the repository. Commit the change on a branch and open a PR as normal.

**Order matters.** Once a key is pinned, the Tray and the Updater reject any manifest without a valid signature:

1. Merge the pin together with a release that is signed (the secret from step 5 must already exist).
2. Check the release assets: `latest.json` and `latest.json.sig` must both be there, on GitHub and in S3.
3. Check that a Tray from that release accepts it before relying on it elsewhere.

Copies running a build older than the pin never check signatures, so they are unaffected until they update by hand.

## 7. Verify a published release

```powershell
curl.exe -L -o latest.json     https://github.com/masgeek/sms-notification-service/releases/latest/download/latest.json
curl.exe -L -o latest.json.sig https://github.com/masgeek/sms-notification-service/releases/latest/download/latest.json.sig
openssl dgst -sha256 -verify update-signing.pub.pem -signature latest.json.sig latest.json
```

Expected output: `Verified OK`. Signing is over the exact bytes of `latest.json`; any re-saving or reformatting breaks it. Each manifest is also valid for 30 days (`expiresAt`); the Updater rejects an expired one until a new release or a Publish S3 run signs a fresh manifest.

## 8. Rotate the key

Pin a second ("next") key **before** you need it, so rotation never strands installed copies.

1. Generate a second pair (steps 2 to 4) and add its public key as a second entry in `PinnedPublicKeys`.
   Ship a release with **both** keys pinned, signed with the current key. Wait until installed copies have updated.
2. Replace the `UPDATE_SIGNING_KEY` secret with the new private key. Releases are now signed by the new key; copies
   with both keys pinned accept them.
3. In a later release, remove the old public key from `PinnedPublicKeys`.

## 9. If the private key leaks

An attacker with the key can sign updates that every pinned copy accepts. Treat it as an incident:

1. Tell IITA IT / Information Security at once.
2. Pause updates: set `"paused": true` on the channel in `latest.json` (or delete the release assets) and re-sign with
   a key you still trust. If the leaked key is the only pinned key, there is no safe signed path: copies must be
   updated by hand (full installer).
3. Rotate as in section 8, then delete the leaked key from GitHub and the backup.

## 10. Checklist

- [ ] Key pair generated on a trusted machine; `Verified OK` seen (step 3)
- [ ] Encrypted backup with IITA IT, opened and confirmed by them (step 4)
- [ ] `UPDATE_SIGNING_KEY` set (environment `release-signing` with required reviewers)
- [ ] Environment `release-signing` exists with required reviewers (the workflow already uses it)
- [ ] Public key pinned in `UpdateSigningKeys.PinnedPublicKeys`; second key planned for rotation
- [ ] First signed release: `latest.json.sig` present and verifies (step 7)
- [ ] Local copies of the private key removed
