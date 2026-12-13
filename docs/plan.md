# FeeSyncer Roadmap

## Implemented Foundation

- Separate SMS, Agent, Tray, Console, and Shared projects
- SQL Server Service Broker listener and retry poller
- Serialized SMS processing with retryable/non-retryable outcomes
- Exponential retry scheduling with jitter (401, 403, 408, 429 and 5xx are retried)
- Startup configuration and database validation
- Standalone MQTT/HTTP school integration Agent
- Resumable student and fee snapshots
- Approved payment write-back
- Tray-based configuration, enrollment, diagnostics, and service management
- Scheduled and manual Fee Processor deployment support
- Self-contained and framework-dependent installers with a versioned `versions\<ver>` + `current` layout
- Signed update manifest (ECDSA P-256, pinned key), signed in CI
- `FeeSyncer.Updater` service and installer (staging, apply behind a busy gate, rollback); see [silent-auto-updater.md](silent-auto-updater.md) for what is still open

## Reliability Priorities

### 1. Cross-Process SMS Claims

Add a database-backed claim/lease or `IN_PROGRESS` transition so two service
instances cannot send the same notification.

### 2. Rate Limiting

Add a configured request-rate policy before introducing parallel SMS sending.
Current batches are sequential, so bulk load affects latency rather than causing
concurrent API floods.

### 3. Circuit Breaker

Pause SMS calls after repeated transient provider failures and probe recovery
after a cooldown.

### 4. Heartbeat Isolation

`MqttEnabled=false` is supported: the Agent polls over HTTP regardless of MQTT.
Heartbeats are still sent from the work loop, so a long job delays them; keep
MQTT outages and long jobs from delaying heartbeats if practical.

### 5. Credential Protection

Protect SQL, SMS, Agent, local API, MQTT, and updater secrets at rest and apply
explicit NTFS permissions during installation.

## Product Improvements

- Validate and normalize phone numbers before sending
- Add throughput, failure, retry, heartbeat, and upload metrics with an exporter
- Add Authenticode signing of the installers (the update manifest is already cryptographically signed)
- Add notification history and richer diagnostics
- Validate all tray fields before saving
- Complete manual notification Amount handling
- Add configurable message templates only if message construction moves locally
- Add provider fallback only after retry/circuit-breaker behavior is defined

## Engineering Priorities

- Make the console installer option meaningful or remove it
- Verify both .NET and Windows Desktop runtimes in framework installation
- Run CI on pull requests (the trigger is commented out; the auto-review workflow was removed)
- Reconcile student contract JSON schema and serializer output
- Add SQL Server integration tests
- Add Agent worker/gateway orchestration tests
- Add installer and tray workflow tests
