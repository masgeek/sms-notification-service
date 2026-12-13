# Audit Follow-Up Checklist

This replaces the historical checklist whose completed states no longer matched
the current implementation.

## Security

- [ ] Remove and rotate any real credentials from development configuration
- [ ] Protect ProgramData configuration files with explicit NTFS ACLs
- [ ] Encrypt or externally store persisted secrets
- [ ] Require HTTPS for production SMS API URLs
- [ ] Require an `fsk_...` runtime Agent token, not length alone
- [ ] Avoid logging raw phone numbers and full provider error bodies where sensitive

## SMS

- [x] Map `description_json` to `SmsNotification.Description`
- [x] Cancel non-retryable failures immediately
- [x] Validate required settings and positive numeric values
- [x] Use a named `HttpClient`
- [x] Use asynchronous listener retry delays
- [x] Bound a repository read to 100 rows
- [x] Retry HTTP 401, 403, 408, 429 and 5xx with backoff instead of cancelling
- [x] Retry the `PROCESSED` status write and continue the batch after a failed row
- [x] Lock `SqlDependency` start/stop and leave `Subscribe` failures to a 30-second re-registration sweep
- [ ] Make batch size configurable and add deterministic ordering
- [ ] Add a database-backed claim to prevent duplicate multi-instance sends
- [ ] Pass cancellation tokens through repository and HTTP operations
- [ ] Honour a `Retry-After` header on SMS 429 responses (429 currently uses the normal retry backoff)
- [ ] Detach listener handlers and dispose all listener resources deterministically

## Agent

- [x] Support MQTT-disabled operation (the HTTP polling loop does not depend on MQTT)
- [x] Keep polling after authentication and protocol errors, and cap `Retry-After` at one hour
- [ ] Decouple heartbeats from long jobs and broker waits
- [ ] Validate MQTT host/scheme consistently (only `ws://` to a non-loopback host with an empty `MqttUsername` is refused today)
- [ ] Validate reconnect minimum does not exceed maximum
- [x] Observe lease-renewal failures before completing jobs
- [ ] Reconcile the student JSON schema with serialized records
- [ ] Add worker, gateway, heartbeat, and updater tests

## Tray

- [x] Provide combined SMS and Agent management
- [x] Perform tray-based enrollment
- [x] Add About access from the Control Panel and tray menu
- [x] Verify installer size and SHA-256 before self-update
- [ ] Validate all settings before save
- [ ] Persist central Agent endpoint edits to Agent configuration
- [ ] Insert the manual Amount field
- [x] Prevent repeated stopped-service notifications
- [ ] Surface service command exit codes
- [ ] Add tests for enrollment, config round-trips, logs, and About

## Installer and CI

- [x] Preserve detected upgrade mode during wizard initialization
- [x] Keep configuration and logs on silent uninstall
- [ ] Make the console selection meaningful or remove it
- [ ] Check `Microsoft.WindowsDesktop.App 10` in the framework installer
- [ ] Harden ProgramData and log directory permissions
- [ ] Make Agent service cleanup as robust as SMS cleanup
- [ ] Run the CI workflow on pull requests (the `pull_request` trigger in `ci.yml` is commented out; the auto-review workflow has been removed)
- [ ] Replace shell-specific cache sentinel commands with PowerShell-native code
