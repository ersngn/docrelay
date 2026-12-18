# T03-T01 design reproductions (PostgreSQL 17.8, throwaway database)

Supporting evidence for `T03.md` §5 (architect review R-1 to R-3). Run on 2026-12-18 in a local, loopback-only
`postgres:17.8-alpine` container in a throwaway database `t03r` (dropped afterwards), as a non-owner role without
`BYPASSRLS` (`t03_app`), with synthetic integer rows. The tables are simplified copies of the Templates tables (same
composite foreign keys, the designed policies, grants and triggers); `app.ws` stands for `app.workspace_id`. Concurrency is
synchronized by a lock-holding session (session A holds its transaction for 3 s; session B starts 1 s later; the wait is
observed in `pg_stat_activity`). These are design reproductions, not tests.

## Raw output

```text
PostgreSQL 17.8 on aarch64-unknown-linux-musl, compiled by gcc (Alpine 15.2.0) 15.2.0, 64-bit
### Without a field-write guard
== R-1 field writes racing a publish, publisher without RS-41 (A FOR UPDATE: no) | B waiting at t+1s: none
after: version 10 published fields=101@1,102@2 description=null
== R-1 field writes racing a publish, publisher holding RS-41 (the designed publish) (A FOR UPDATE: yes) | B waiting at t+1s: Lock:transactionid
   Time: 1955.899 ms (00:01.956)
after: version 10 published fields=100@0,101@1,102@2 description=null
== R-2 version-row update racing a publish (A FOR UPDATE: yes) | B waiting at t+1s: Lock:transactionid
   Time: 1966.173 ms (00:01.966)
after: version 10 published fields=100@0,101@1 description=null
### With guard_field_write
== R-1 with guard, publisher without RS-41 (A FOR UPDATE: no) | B waiting at t+1s: Lock:transactionid
   ERROR:  fields of a non-draft version are immutable
   Time: 1953.232 ms (00:01.953)
   ERROR:  current transaction is aborted, commands ignored until end of transaction block
after: version 10 published fields=100@0,101@1 description=null
== R-1 with guard, publisher holding RS-41 (A FOR UPDATE: yes) | B waiting at t+1s: Lock:transactionid
   Time: 1957.257 ms (00:01.957)
   ERROR:  fields of a non-draft version are immutable
   ERROR:  current transaction is aborted, commands ignored until end of transaction block
after: version 10 published fields=100@0,101@1 description=null
== R-1 with guard, delete only (A FOR UPDATE: yes) | B waiting at t+1s: Lock:transactionid
   Time: 1961.644 ms (00:01.962)
   ERROR:  fields of a non-draft version are immutable
after: version 10 published fields=100@0,101@1 description=null
### Control: a draft field replacement as the runtime role still works
              ?column?               
-------------------------------------
 draft fields after replace: 110,111
(1 row)

### R-3 template rows (each statement separately; errors follow their label)
-- R-3a RS-40 on draft, published, archived rows (expect 3 rows)
   1:draft,2:published,3:archived
-- R-3b pointer moved backwards (expect refusal)
   ERROR:  pointer moved backwards
   CONTEXT:  PL/pgSQL function t.guard_template_transition() line 9 at RAISE
-- R-3c pointer cleared (expect refusal)
   ERROR:  pointer change refused
   CONTEXT:  PL/pgSQL function t.guard_template_transition() line 7 at RAISE
-- R-3d archived row changed (expect refusal)
   ERROR:  archived template is immutable
   CONTEXT:  PL/pgSQL function t.guard_template_transition() line 3 at RAISE
-- R-3e un-archive (expect refusal)
   ERROR:  archived template is immutable
   CONTEXT:  PL/pgSQL function t.guard_template_transition() line 3 at RAISE
-- R-3f published to draft (expect refusal)
   ERROR:  template status transition refused
   CONTEXT:  PL/pgSQL function t.guard_template_transition() line 5 at RAISE
-- R-3g pointer to a draft version (expect policy refusal)
   ERROR:  new row violates row-level security policy "template_pointer_published" for table "templates"
-- R-3h promote then point, one transaction (expect 1 row each)
   BEGIN
   UPDATE 1
   1|published|10
   UPDATE 1
   ROLLBACK
-- R-3i archive a published template (expect 1 row, pointer kept)
   BEGIN
   2|archived|21
   UPDATE 1
   ROLLBACK
-- R-3j locking read of a published version row (RR-4, expect 0)
   0
-- R-3k update a published version row (expect UPDATE 0)
   UPDATE 0
done
```

## Schema, policies, grants and the template guard

```sql
DROP DATABASE IF EXISTS t03r; CREATE DATABASE t03r;
\c t03r
DROP ROLE IF EXISTS t03_app; CREATE ROLE t03_app NOLOGIN NOSUPERUSER NOBYPASSRLS;
CREATE SCHEMA t; GRANT USAGE ON SCHEMA t TO t03_app;
CREATE TABLE t.templates(id int NOT NULL, ws int NOT NULL, status text NOT NULL, ptr int NULL, version bigint NOT NULL DEFAULT 1, PRIMARY KEY(id), UNIQUE(ws,id));
CREATE TABLE t.versions(id int NOT NULL, ws int NOT NULL, template_id int NOT NULL, revision int NOT NULL, status text NOT NULL, published_at timestamptz NULL, name text NULL, description text NULL, version bigint NOT NULL DEFAULT 1, PRIMARY KEY(id), UNIQUE(ws,id), UNIQUE(ws,template_id,id),
  FOREIGN KEY (ws,template_id) REFERENCES t.templates(ws,id));
ALTER TABLE t.templates ADD FOREIGN KEY (ws,id,ptr) REFERENCES t.versions(ws,template_id,id);
CREATE TABLE t.fields(id int PRIMARY KEY, ws int NOT NULL, version_id int NOT NULL, position int NOT NULL, label text NOT NULL, FOREIGN KEY (ws,version_id) REFERENCES t.versions(ws,id));
ALTER TABLE t.templates ENABLE ROW LEVEL SECURITY; ALTER TABLE t.templates FORCE ROW LEVEL SECURITY;
ALTER TABLE t.versions ENABLE ROW LEVEL SECURITY; ALTER TABLE t.versions FORCE ROW LEVEL SECURITY;
ALTER TABLE t.fields ENABLE ROW LEVEL SECURITY; ALTER TABLE t.fields FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant ON t.templates USING (ws = NULLIF(current_setting('app.ws', true),'')::int) WITH CHECK (ws = NULLIF(current_setting('app.ws', true),'')::int);
CREATE POLICY tenant ON t.versions USING (ws = NULLIF(current_setting('app.ws', true),'')::int) WITH CHECK (ws = NULLIF(current_setting('app.ws', true),'')::int);
CREATE POLICY tenant ON t.fields USING (ws = NULLIF(current_setting('app.ws', true),'')::int) WITH CHECK (ws = NULLIF(current_setting('app.ws', true),'')::int);
CREATE POLICY version_update_from_draft ON t.versions AS RESTRICTIVE FOR UPDATE USING (status = 'draft')
  WITH CHECK ((status = 'draft' AND published_at IS NULL AND name IS NULL) OR (status = 'published' AND published_at IS NOT NULL AND name IS NOT NULL));
CREATE POLICY fields_ins ON t.fields AS RESTRICTIVE FOR INSERT WITH CHECK (EXISTS (SELECT 1 FROM t.versions v WHERE v.ws = fields.ws AND v.id = fields.version_id AND v.status = 'draft'));
CREATE POLICY fields_del ON t.fields AS RESTRICTIVE FOR DELETE USING (EXISTS (SELECT 1 FROM t.versions v WHERE v.ws = fields.ws AND v.id = fields.version_id AND v.status = 'draft'));
CREATE POLICY template_pointer_published ON t.templates AS RESTRICTIVE FOR UPDATE USING (true)
  WITH CHECK (ptr IS NULL OR EXISTS (SELECT 1 FROM t.versions v WHERE v.ws = templates.ws AND v.template_id = templates.id AND v.id = templates.ptr AND v.status = 'published'));
-- templates transition guard (OD-T03-5) incl. forward-only pointer (MAJOR-3b)
CREATE FUNCTION t.guard_template_transition() RETURNS trigger LANGUAGE plpgsql SECURITY INVOKER SET search_path = pg_catalog AS $$
BEGIN
  IF OLD.status = 'archived' THEN RAISE EXCEPTION 'archived template is immutable' USING ERRCODE = 'check_violation'; END IF;
  IF NEW.status <> OLD.status AND NOT ((OLD.status, NEW.status) IN (('draft','published'),('draft','archived'),('published','archived'))) THEN
    RAISE EXCEPTION 'template status transition refused' USING ERRCODE = 'check_violation'; END IF;
  IF NEW.ptr IS DISTINCT FROM OLD.ptr THEN
    IF NEW.ptr IS NULL OR NEW.status <> 'published' THEN RAISE EXCEPTION 'pointer change refused' USING ERRCODE = 'check_violation'; END IF;
    IF OLD.ptr IS NOT NULL AND (SELECT revision FROM t.versions WHERE ws = NEW.ws AND id = NEW.ptr) <= (SELECT revision FROM t.versions WHERE ws = OLD.ws AND id = OLD.ptr) THEN
      RAISE EXCEPTION 'pointer moved backwards' USING ERRCODE = 'check_violation'; END IF;
  END IF;
  RETURN NEW;
END $$;
REVOKE ALL ON FUNCTION t.guard_template_transition() FROM PUBLIC;
CREATE TRIGGER guard_template_transition BEFORE UPDATE ON t.templates FOR EACH ROW EXECUTE FUNCTION t.guard_template_transition();
ALTER TABLE t.templates ENABLE ALWAYS TRIGGER guard_template_transition;
GRANT SELECT, UPDATE (status, ptr, version) ON t.templates TO t03_app;
GRANT SELECT, UPDATE (status, published_at, name, description, version) ON t.versions TO t03_app;
GRANT SELECT, INSERT, DELETE ON t.fields TO t03_app;
INSERT INTO t.templates VALUES (1,1,'draft',NULL,1),(2,1,'draft',NULL,1),(3,1,'draft',NULL,1);
INSERT INTO t.versions VALUES (10,1,1,1,'draft',NULL,NULL,NULL,1),(20,1,2,1,'published',now(),'P',NULL,2),(21,1,2,2,'published',now(),'P2',NULL,2),(30,1,3,1,'draft',NULL,NULL,NULL,1);
UPDATE t.templates SET status='published', ptr=21 WHERE id=2;
UPDATE t.templates SET status='archived' WHERE id=3;
INSERT INTO t.fields VALUES (100,1,10,0,'a'),(101,1,10,1,'b');
```

## Field-write guard

```sql
CREATE FUNCTION t.guard_field_write() RETURNS trigger LANGUAGE plpgsql SECURITY INVOKER SET search_path = pg_catalog AS $$
DECLARE r record;
BEGIN
  IF TG_OP = 'DELETE' THEN r := OLD; ELSE r := NEW; END IF;
  -- Locking read of the parent version as the invoker: waits for a concurrent publish (RS-41) and, because the restrictive
  -- UPDATE policy hides published rows from locking reads (RR-4), finds nothing once the version is published.
  PERFORM 1 FROM t.versions v WHERE v.ws = r.ws AND v.id = r.version_id AND v.status = 'draft' FOR SHARE;
  IF NOT FOUND THEN RAISE EXCEPTION 'fields of a non-draft version are immutable' USING ERRCODE = 'check_violation'; END IF;
  IF TG_OP = 'DELETE' THEN RETURN OLD; END IF; RETURN NEW;
END $$;
REVOKE ALL ON FUNCTION t.guard_field_write() FROM PUBLIC;
CREATE TRIGGER guard_field_write BEFORE INSERT OR DELETE ON t.fields FOR EACH ROW EXECUTE FUNCTION t.guard_field_write();
ALTER TABLE t.fields ENABLE ALWAYS TRIGGER guard_field_write;
```

## Race driver

```bash
#!/usr/bin/env bash
S_OUT=<scratch>/t03b.out
# usage: race.sh <label> <A_lock: yes|no> <B_sql>   (resets version 10 to draft with fields 100,101 first)
P="docker exec -i t02t03-pg psql -q -X -U docrelay_admin -d t03r"
$P >/dev/null 2>&1 <<'SQL'
ALTER TABLE t.fields DISABLE TRIGGER USER;
DELETE FROM t.fields WHERE version_id=10; UPDATE t.versions SET status='draft', published_at=NULL, name=NULL, description=NULL, version=1 WHERE id=10;
INSERT INTO t.fields VALUES (100,1,10,0,'a'),(101,1,10,1,'b');
ALTER TABLE t.fields ENABLE TRIGGER USER;
ALTER TABLE t.fields ENABLE ALWAYS TRIGGER guard_field_write;
SQL
LOCK=""; [ "$2" = yes ] && LOCK="SELECT id FROM t.versions WHERE id=10 FOR UPDATE;"
( $P <<SQL
BEGIN; SELECT set_config('app.ws','1',true); SET LOCAL ROLE t03_app;
$LOCK
UPDATE t.versions SET status='published', published_at=clock_timestamp(), name='n', version=version+1 WHERE id=10;
SELECT pg_sleep(3); COMMIT;
SQL
) >/dev/null 2>&1 &
sleep 1
( $P 2>&1 <<SQL
\timing on
BEGIN; SELECT set_config('app.ws','1',true) \g /dev/null
SET LOCAL ROLE t03_app;
$3
COMMIT;
SQL
) > $S_OUT 2>&1 &
sleep 1
W=$(docker exec t02t03-pg psql -At -U docrelay_admin -d t03r -c "select coalesce(string_agg(wait_event_type||':'||wait_event, ','),'none') from pg_stat_activity where datname='t03r' and state='active' and query not like '%pg_sleep%' and query not like '%pg_stat_activity%'")
wait
echo "== $1 (A FOR UPDATE: $2) | B waiting at t+1s: $W"
grep -E "ERROR|Time" $S_OUT | sed 's/^/   /'
docker exec t02t03-pg psql -At -U docrelay_admin -d t03r -c "select 'after: version 10 ' || status || ' fields=' || (select string_agg(id::text||'@'||position, ',' order by id) from t.fields where version_id=10) || ' description=' || coalesce(description,'null') from t.versions where id=10"
```

## Runner

```bash
#!/usr/bin/env bash
# T03-T01 design reproductions (throwaway database t03r in a local postgres:17.8-alpine container; synthetic rows only).
S=<scratch>
P="docker exec -i t02t03-pg psql -q -X -U docrelay_admin"
docker exec t02t03-pg psql -At -U docrelay_admin -d docrelay -c "select version()"
$P -d docrelay < $S/t03-r-setup.sql 2>&1 | grep -v NOTICE
B_FIELDS="INSERT INTO t.fields VALUES (102,1,10,2,'c');
DELETE FROM t.fields WHERE version_id=10 AND position=0;"
echo "### Without a field-write guard"
$S/race.sh "R-1 field writes racing a publish, publisher without RS-41" no "$B_FIELDS"
$S/race.sh "R-1 field writes racing a publish, publisher holding RS-41 (the designed publish)" yes "$B_FIELDS"
$S/race.sh "R-2 version-row update racing a publish" yes "UPDATE t.versions SET description='x' WHERE id=10;"
echo "### With guard_field_write"
$P -d t03r < $S/t03-r-fieldguard.sql
$S/race.sh "R-1 with guard, publisher without RS-41" no "$B_FIELDS"
$S/race.sh "R-1 with guard, publisher holding RS-41" yes "$B_FIELDS"
$S/race.sh "R-1 with guard, delete only" yes "DELETE FROM t.fields WHERE version_id=10 AND position=0;"
echo "### Control: a draft field replacement as the runtime role still works"
$P -d t03r 2>&1 <<'SQL'
ALTER TABLE t.fields DISABLE TRIGGER USER;
DELETE FROM t.fields WHERE version_id=10; UPDATE t.versions SET status='draft', published_at=NULL, name=NULL, version=1 WHERE id=10;
INSERT INTO t.fields VALUES (100,1,10,0,'a');
ALTER TABLE t.fields ENABLE TRIGGER USER;
ALTER TABLE t.fields ENABLE ALWAYS TRIGGER guard_field_write;
BEGIN; SELECT set_config('app.ws','1',true) \g /dev/null
SET LOCAL ROLE t03_app;
SELECT id FROM t.versions WHERE id=10 FOR UPDATE \g /dev/null
DELETE FROM t.fields WHERE version_id=10;
INSERT INTO t.fields VALUES (110,1,10,0,'x'),(111,1,10,1,'y');
COMMIT;
SELECT 'draft fields after replace: ' || string_agg(id::text, ',') FROM t.fields WHERE version_id=10;
SQL
echo "### R-3 template rows (each statement separately; errors follow their label)"
for stmt in \
 "R-3a RS-40 on draft, published, archived rows (expect 3 rows)|SELECT string_agg(id||':'||status, ',' ORDER BY id) FROM (SELECT id, status FROM t.templates WHERE id IN (1,2,3) FOR NO KEY UPDATE) x;" \
 "R-3b pointer moved backwards (expect refusal)|UPDATE t.templates SET ptr=20, version=version+1 WHERE id=2;" \
 "R-3c pointer cleared (expect refusal)|UPDATE t.templates SET ptr=NULL WHERE id=2;" \
 "R-3d archived row changed (expect refusal)|UPDATE t.templates SET version=version+1 WHERE id=3;" \
 "R-3e un-archive (expect refusal)|UPDATE t.templates SET status='published' WHERE id=3;" \
 "R-3f published to draft (expect refusal)|UPDATE t.templates SET status='draft', ptr=NULL WHERE id=2;" \
 "R-3g pointer to a draft version (expect policy refusal)|UPDATE t.templates SET status='published', ptr=10 WHERE id=1;" \
 "R-3h promote then point, one transaction (expect 1 row each)|BEGIN; UPDATE t.versions SET status='published', published_at=now(), name='n1', version=version+1 WHERE id=10 AND status='draft'; UPDATE t.templates SET status='published', ptr=10, version=version+1 WHERE id=1 RETURNING id, status, ptr; ROLLBACK;" \
 "R-3i archive a published template (expect 1 row, pointer kept)|BEGIN; UPDATE t.templates SET status='archived', version=version+1 WHERE id=2 RETURNING id, status, ptr; ROLLBACK;" \
 "R-3j locking read of a published version row (RR-4, expect 0)|SELECT count(*) FROM (SELECT id FROM t.versions WHERE id=20 FOR SHARE) x;" \
 "R-3k update a published version row (expect UPDATE 0)|UPDATE t.versions SET name='changed' WHERE id=20;" ; do
  label="${stmt%%|*}"; sql="${stmt#*|}"
  echo "-- $label"
  $P -d t03r -At 2>&1 <<SQL | sed 's/^/   /'
SELECT set_config('app.ws','1',false) \g /dev/null
SET ROLE t03_app;
\set QUIET off
$sql
SQL
done
$P -d docrelay -c "DROP DATABASE t03r;" -c "DROP ROLE t03_app;"
echo done
```
