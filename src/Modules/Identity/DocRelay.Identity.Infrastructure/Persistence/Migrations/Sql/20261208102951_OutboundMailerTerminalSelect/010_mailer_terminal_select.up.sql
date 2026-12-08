-- ADR-015 Amendment A7 (I01-T04, owner-approved option A): PostgreSQL applies a role's SELECT policies to the new row of
-- an UPDATE that reads the table (a WHERE clause referencing its columns), not only to RETURNING. The mailer's fenced
-- finishes (`WHERE id = $1 AND lease_token = $2 AND status = 'sending'`) therefore need the terminal row they write to
-- pass a mailer SELECT policy; under `outbound_mailer_select` alone, every move to 'sent' or 'dead' failed with 42501
-- (PostgreSQL 17.8, reproduced). This permissive SELECT policy admits terminal rows to docrelay_mailer only until they
-- expire. It changes no grant, no UPDATE policy, no CHECK and no other role: terminal rows stay outside
-- `outbound_mailer_update`'s USING, so the mailer still cannot change them. Accepted development risk: the encrypted
-- payload of a terminal row stays readable by the mailer, which holds the means to decrypt it, until expires_at.
CREATE POLICY "outbound_mailer_terminal_select" ON "identity"."outbound_messages" AS PERMISSIVE FOR SELECT TO "docrelay_mailer"
  USING ("status" IN ('sent', 'dead') AND "expires_at" > now());
