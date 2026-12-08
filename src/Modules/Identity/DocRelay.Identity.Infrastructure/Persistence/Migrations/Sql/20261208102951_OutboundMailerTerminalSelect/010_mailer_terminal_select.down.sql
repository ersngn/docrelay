-- Reverts ADR-015 Amendment A7's terminal-row SELECT policy (the mailer's fenced finishes fail again without it).
DROP POLICY "outbound_mailer_terminal_select" ON "identity"."outbound_messages";
