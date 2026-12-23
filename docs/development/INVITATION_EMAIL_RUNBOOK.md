# Runbook: invitation email delivery

**Status:** for the invitation emails of N01 (Automation module), with synthetic recipients in development. This document approves
nothing. Production sending stays disabled until the owner closes the open gates (`docs/evidence/N01.md` §15.5). For keys and failed
expiry jobs, §14.11 there lists what is tested and what was only observed once or calculated.

Verification emails are a separate channel with their own key ring and events, and **without a switch of their own**: see "Verification
email" in `LOCAL_ENVIRONMENT.md`. Both channels use the same `Email:Smtp` settings; without `Email:Smtp:Host` neither sends anything.

## 1. How an invitation is delivered

1. The API stores a notification (`automation.notifications`, `queued`) with its encrypted content, and two jobs: the send job in the
   `email` lane and the expiry job in the `default` lane.
2. The Worker's email lane takes a send job only while its gate is open. It commits an attempt (`automation.delivery_attempts`,
   `sending`), submits the message once over SMTP and records the result.
3. The expiry job runs when the content expires: 72 hours after queueing, or earlier when the link expires earlier. It ends a
   notification that is still open and erases its content. It needs no SMTP server and no key.

**Rules for everybody who works with it:**
- **A message that the server may have accepted is never sent again.** Never set a notification, an attempt, a job or a queue entry
  back by hand to repeat it.
- `sent` means that the mail server accepted the message, not that it arrived. `failed` does not prove that the recipient did not get
  the link.
- Ids and codes are enough for every step below. Never read or copy `delivery_address` or `protected_payload`, and never put an address
  or a link into a ticket or chat.

## 2. Settings

| Setting | Host | Meaning | A change takes effect |
|---|---|---|---|
| `Automation:EmailDelivery:Enabled` | Worker | The kill switch. Only `true` is on; anything else, also nothing, is off | before the next email when it stands in a configuration file; an environment variable needs a Worker restart |
| `Automation:EmailDelivery:RecipientOrigin` | Worker | Origin of the recipient's link: https. http only for a loopback address in `Development` or `Testing` | the same |
| `Automation:NotificationProtection:KeyDirectory` | API and Worker | The key ring that protects the content: one existing, absolute directory, the same for both hosts, never the directory of another key ring | after a restart. Each process opens the ring again about once a minute and then sees changed files. That is no deadline for a revocation (§5) |
| `Automation:NotificationProtection:GenerateKeys` | exactly one API instance | `true` lets this instance create keys. The Worker never creates one | after a restart |
| `Email:Smtp:*` | Worker | The mail server | after a restart |

Fixed values (owner decision OD-N01-8): 8 attempts; a random delay between them of up to 1 minute, then 2, 4 and so on, at most 2 hours;
25 seconds per send; a pause of 30 seconds, doubling to 15 minutes.

## 3. Stop and start sending

The switch stops the invitation emails of **all** workspaces. A stop for one workspace does not exist yet (K02).

1. Set `Automation:EmailDelivery:Enabled` to `false`. If it is an environment variable, restart the Worker.
2. Check the Worker's log: event 46101 with `Automation:EmailDelivery:Enabled (off)`. It comes at once, also while the lane is paused.
3. A send in progress ends and is recorded. After that nothing is taken from the lane and no attempt is used.
4. Waiting messages stay `queued`. When their content expires they end as `failed` with `expired` and are not sent later.
5. To start again, set it to `true`. Event 46102 reports the open lane, also when the lane is open from the Worker's start.

## 4. Events

Events name jobs, notifications, settings and codes, never an address, a name or a link. No alarm exists yet (NFR-08 is open). Watch every
**Error** event, and 46101 when the lane should be open. The Worker reports the lane's state once at its start (46101 or 46102) and then every
change.

| Event | Level | Meaning | What to do |
|---|---|---|---|
| 46101 | Warning | The lane is closed; the reason names the setting | Correct that setting (§2). Key ring: §5 |
| 46102 | Information | The lane is open | Nothing |
| 46103 | Warning | The lane is paused until the time shown: the server cannot be reached, refuses the TLS connection, the login or the sender, demands a login that is not configured, or left three messages without a definite answer | Check the mail server and the SMTP settings. After the pause the lane tries one message by itself. A certificate whose revocation service (OCSP or CRL) cannot be reached has the same effect; the notifications then show `tls_failed` |
| 46104 | Warning | A cycle of the lane failed | Usually the database. The lane goes on by itself |
| 46001 | Error | A job could not be ended | Check the database. The job is taken again after its lease of two minutes. During an outage of the tenant database it repeats for every job that has used up its attempts; look for 46012 afterwards. If the same job repeats this although the database works, report a defect |
| 46002 | Warning | Preparing an attempt failed; nothing was sent | Nothing. The attempt is repeated later |
| 46003 | Warning | The send failed in an unexpected way; its outcome is unknown unless the server had already answered | Report a defect if it repeats. Never send again by hand |
| 46004 | Error | The result of an attempt could not be stored | Check the database. If the message was handed to the server (its attempt is `sending`), the notification ends as `outcome_unknown`; see §6.6. Otherwise it is tried again |
| 46005 | Warning | The server accepted a message after its job had ended; the late result was dropped | Nothing is sent again. The email probably arrived, whatever the notification says |
| 46006 | Warning | A lease renewal failed | Nothing. It is tried again |
| **46007** | Error | A send ignored its time limit and is no longer waited for | Wait for 46008 with the same job id. Without it: §6.1 |
| 46008 | Warning | That send ended after all | Nothing |
| 46009 | Warning | The result is stored, but the queue entry could not be updated | Nothing. The entry is corrected when it is next taken |
| 46010 | Error | The sender could not be created | A deployment or configuration defect. The lane pauses; correct it and restart the Worker |
| **46011** | Error | A send has its result, but its connection does not end | §6.1 |
| **46012** | Error | A database job of a module ended without its effect. For `automation.expire_notification`, after 20 attempts over some hours (about 40 minutes when the Worker cannot log in to the tenant database): the encrypted content can still be stored. **It comes only once the job can be ended in the tenant database.** Until then 46001 repeats, and during the attempts before that neither event names the job | §6.4 |
| **47001** | Error | API: invitations cannot be queued; the reason names the setting. Sending an invitation fails for the user until this is corrected | §5 |
| 47002 | Warning | The stored content cannot be read or does not belong to its row; nothing was sent and the notification ends as `payload_invalid` | Expected for the messages of a key that was revoked (§5). Otherwise find out who changed the row, or whether data of two databases was mixed, and treat it as a security finding |

## 5. The key ring

| What you see | Cause | What to do |
|---|---|---|
| 46101 with `KeyDirectory (no usable key)` in a new environment | The directory is empty | Normal until the API has queued the first invitation; the Worker then opens the lane within seconds |
| The same later: a damaged or unreadable file | **One** such file is enough, for example an empty or cut-off copy, or missing permissions. No other event names it | Look at the files (`key-….xml`) and their permissions. Restore the damaged file from the backup, or move it away if it is no key of this ring |
| The same later: every key has ended | Keys live 90 days. The API instance that may create keys has not queued an invitation in the last days of the newest one | The next invitation queued through that instance creates a key. Until then the other instances refuse invitations (47001). The Worker then opens the lane and sends what waits; keep the old key files for that |
| The same later: the key files are gone | For example an unmounted volume. A running API that has used the ring refuses invitations (47001) and creates no new key | Bring the files back. **Do not restart the API before that:** after a restart, the instance that may create keys starts a new ring in the empty directory, and a Worker with the old files cannot read it |
| The same later: the keys were revoked | | A new key is needed. **A revocation does not act at once:** the API and the Worker each go on with the ring in memory until they open it again, about once a minute. Until then the API still encrypts with the revoked key and creates no new one, and the Worker still reads messages of that key and would send them. **The minute is no deadline:** a message that was read before is still sent, which can take 25 seconds, or longer when a send ignores its limit (§6.1). After that, the next invitation queued through the instance that may create keys creates the new key, and messages of the revoked key end as `payload_invalid` with event 47002, which is expected here. Never remove a revocation file. A tested procedure does not exist yet (§8) |
| 46101 or 47001 with `(missing or not an existing absolute path)` | The setting is missing or wrong, or the directory does not exist | Correct the setting or the directory. It is never created for you |
| 46101 or 47001 with `(also configured for another key ring)` | The directory is the one of the API's session keys or of the verification emails | Use a directory of its own |
| Notifications stay `queued` with `key_unavailable`, and the lane is open | The Worker reads **another usable** ring than the API writes to | Point both hosts at the same directory and restart the Worker. The messages go out at their next attempt, up to two hours later. If this is not corrected within about 14 hours, they end as `failed` |
| 47001 with `(no usable key)` | This API instance finds no current key and may not create one; or a key file is damaged, unreadable or gone | Set `GenerateKeys` on exactly one API instance and queue an invitation through it. Otherwise as above |

**Never delete or replace a key while notifications are `queued`.** Their content cannot be read any more; they end as `failed` and the
business has to send again. Never copy keys into tickets, logs or the repository.

## 6. Procedures

### 6.1 Restart the Worker after 46007 or 46011
A send or its connection is still in memory, with the readable message. Restart the Worker. That never causes a second send: the result is
already stored, or the attempt ends as `outcome_unknown`.

### 6.2 Deploy a new version
1. Stop the old Worker.
2. Run the Migrator.
3. Start the API and the Worker.

A Worker from before N01 does not know the lane: it would end the email job as dead and leave the notification `queued` with its content.
**From the story that queues the first invitation (K02) on, never go back to a Worker from before N01.**

At a stop the Worker finishes a send in progress, for at most 35 seconds. If that is not enough, the attempt ends as `outcome_unknown`.

### 6.3 Restore a database
A restored database brings back notifications that were `queued` when the backup was taken. Their emails may have gone out since then, and
DocRelay cannot know that.

1. Switch the lane off (§3) or stop the Worker **before** the restore.
2. Restore the database. Keep the current key ring; it still holds the older keys.
3. Start the Worker with the lane off. The expiry jobs run in the default lane and end the restored notifications when their content
   expires, after 72 hours at the latest. New invitations wait during this time too; an operation that ends the restored ones at once does
   not exist yet (H05).
4. Switch the lane on only when no restored notification is open any more:
   ```sql
   SELECT count(*) FROM automation.notifications
   WHERE status IN ('queued', 'sending') AND created_at < '<time of the restore>';
   ```
   Businesses that still need an invitation send a new one.

### 6.4 The expiry job ended dead (46012, `automation.expire_notification`)
The notification can still be open with its encrypted content. It is not sent after its expiry, because every attempt checks that first.

1. Look at it with the job id of the event:
   ```sql
   SELECT n.id, n.status, n.last_error_code, n.payload_expires_at
   FROM messaging.jobs j JOIN automation.notifications n ON n.id = j.resource_id WHERE j.id = '<job id>';
   ```
2. `sent`, `bounced` or `failed`: the content is already erased. Nothing to do.
3. `queued` or `sending`: while the lane is open, the next attempt of its send job ends it. Look again after two hours.
4. If it stays open, no operation of the product ends it yet (H05). **In a development database only,** the database administrator does
   what the expiry job would have done:
   ```sql
   BEGIN;
   SELECT id FROM automation.notifications WHERE id = '<notification id>' FOR UPDATE;
   UPDATE automation.notifications n
   SET status = 'failed', protected_payload = NULL,
       last_error_code = CASE WHEN EXISTS (SELECT 1 FROM automation.delivery_attempts a
                                           WHERE a.notification_id = n.id AND a.status = 'sending') THEN 'outcome_unknown' ELSE 'expired' END
   WHERE n.id = '<notification id>' AND n.status IN ('queued', 'sending');
   UPDATE automation.delivery_attempts SET status = 'failed', error_code = 'outcome_unknown', finished_at = clock_timestamp()
   WHERE notification_id = '<notification id>' AND status = 'sending';
   COMMIT;
   ```
5. The code in the event says why the job failed. Report it as a defect: the 72-hour limit holds only while expiry jobs succeed.

### 6.5 A queue entry reads `running` for up to two hours
Expected after `key_unavailable`: the runtime holds the entry so that nobody repeats the attempt too early. Nothing runs meanwhile, and a
restart of the Worker does not shorten it. **Do not change `lease_until`:** that would only use up an attempt.

### 6.6 Uncertain results (`outcome_unknown`)
The server may have accepted the message, or not. The business asks the recipient. If the email did not arrive, a **new** invitation with a
new link is needed; the old one is never sent again. Many of them at once, with event 46103, mean that the mail server accepts recipients
and then hangs: solve that first.

## 7. Looking at the state

Database administrator, development database only:
```sql
SELECT id, status, last_error_code, created_at, payload_expires_at, sent_at
FROM automation.notifications ORDER BY created_at DESC LIMIT 20;

SELECT notification_id, attempt_no, status, error_code, created_at, finished_at
FROM automation.delivery_attempts ORDER BY created_at DESC LIMIT 20;

SELECT j.id, j.job_type, j.status, j.last_error_code, q.status AS queue_status, q.attempt_count, q.available_at, q.lease_until
FROM messaging.jobs j JOIN messaging.dispatch_queue q ON q.job_id = j.id
WHERE j.job_type LIKE 'automation.%' ORDER BY j.created_at DESC LIMIT 20;
```

| `status` | `last_error_code` | Meaning |
|---|---|---|
| `queued` | none | Waits for its first attempt |
| `queued` | `connection_failed`, `tls_failed`, `auth_failed`, `service_unavailable`, `sender_rejected`, `smtp_4xx`, `submission_interrupted` | The last attempt was definitely not accepted; it is repeated by itself |
| `queued` | `key_unavailable` | §5 |
| `queued` | `handler_failed` | Preparing the last attempt failed; it is repeated by itself |
| `sending` | as before | A send is in progress, or its Worker ended. Then the next attempt ends it as `outcome_unknown` |
| `sent` | none | Accepted by the mail server |
| `bounced` | `recipient_rejected` | The server refused this recipient |
| `failed` | `outcome_unknown` | §6.6 |
| `failed` | `expired` | Its content expired before it could be sent |
| `failed` | `message_rejected` | The server refused the message |
| `failed` | `recipient_invalid`, `message_too_large`, `message_invalid` | The message cannot be sent as it is; the server was not called |
| `failed` | `payload_invalid` | See event 47002 |
| `failed` | a code of a repeated attempt, or `attempts_exhausted` | All eight attempts are used |
| `failed` | `scope_mismatch` | The queue entry was in the wrong lane. Report a defect |

## 8. Not available yet

- **Required by the owner before production or any real recipient:** durable recovery and verification of failed secret-expiry jobs; monitoring and alerting for retained
  expired ciphertext, which covers 46001 and 46012 and identifies such content independently of them; key rotation, key availability and revocation procedures that also consider
  sends in progress.
- Alarms and metrics (NFR-08); an operator view and a way to resolve `outcome_unknown` (H05).
- A sending limit and a stop for one workspace (K02); fairness between workspaces in the lane (D-09): one business whose recipients' server
  hangs can keep the lane paused for everybody.
- `delivered`, later bounces and a suppression list (N03).
- Key storage, lifetime and rotation for production, and the deletion of addresses and old rows (D-05). Erased content stays readable in WAL,
  backups and restored databases for as long as its key exists.
