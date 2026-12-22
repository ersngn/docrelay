// The Compose project and the volume of one instance.
import { randomUUID } from "node:crypto";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { PSQL, PSQL_SERVER } from "./change.mjs";
import { inspectDocker } from "./docker.mjs";
import { Stop } from "./failure.mjs";
import { INSTANCE_LABEL } from "./settings.mjs";

export const newInstanceId = () => randomUUID();

/**
 * Adds idle(): resolves when none of the object's operations is running any more. The shutdown waits for it, so that an interrupted
 * operation cannot still change something after the end was reported.
 */
export function trackOperations(operations) {
  const running = new Set();
  const tracked = Object.fromEntries(Object.entries(operations).map(([name, operation]) => [name, (...args) => {
    const work = operation(...args);
    running.add(work);
    work.catch(() => {}).then(() => running.delete(work));
    return work;
  }]));
  return { ...tracked, async idle() { while (running.size > 0) await Promise.allSettled([...running]); } };
}

/**
 * @param endpoint the local Docker socket that was checked; every command is pinned to it
 * @param engineId the engine that the run recorded; an address alone can be taken over by another engine. null: none is recorded
 */
export function createInfrastructure({ instance, root, run, change, endpoint, engineId = null }) {
  const env = { DOCKER_HOST: endpoint };
  const inspect = () => inspectDocker({ env, run, instance });
  const sameEngine = (docker) => { if (engineId !== null && docker.engineId !== engineId) throw new Stop("Docker does not answer as the engine this start was checked with.", "Nothing more was created. Look at \"docker context ls\", then run pnpm dev again."); return docker; };
  return trackOperations({
    inspect,
    /** Creates the volume and proves it is ours: Docker reports success for an existing volume without changing its label. */
    async createVolume(instanceId) {
      sameEngine(await inspect());
      const created = await change("docker", ["volume", "create", "--label", `${INSTANCE_LABEL}=${instanceId}`, instance.volume], { env });
      const { volume } = sameEngine(await inspect());
      if (!created.ok || volume.state !== "present" || volume.instanceId !== instanceId) throw new Stop("The database volume could not be created as ours.", "Nothing was changed in an existing volume. Run pnpm dev:doctor.");
    },
    async up(configuration, seconds, { signal, record } = {}) {
      sameEngine(await inspect());
      const reply = await change("docker", ["compose", "-p", instance.project, "-f", join(root, "infra/docker/compose.yaml"),
        "-f", fileURLToPath(new URL("../compose.dev.yaml", import.meta.url)), "--env-file", join(configuration, "compose.env"),
        "up", "-d", "--wait", "--wait-timeout", String(seconds), "postgres", "mailpit"], { env, timeout: (seconds + 20) * 1000, signal, record });
      if (!reply.ok) throw new Stop("PostgreSQL and Mailpit did not become healthy.", `Look at: docker compose -p ${instance.project} logs. The database volume was not changed.`);
      sameEngine(await inspect()); // before any query
    },
    /**
     * Stops our containers, each only if it carries the instance id and the engine is the recorded one. True only when Docker confirms
     * afterwards that none of them runs; "no answer" or another engine is never taken for "stopped".
     */
    async stop(instanceId) {
      const running = async () => { const docker = await inspect(); return docker.volume.state === "unknown" || (engineId !== null && docker.engineId !== engineId) ? null : [...docker.services].filter(([, c]) => c.running); };
      for (const [name, container] of await running() ?? []) if (instanceId && container.instanceId === instanceId) await change("docker", ["stop", "-t", "30", name], { env, timeout: 60_000 });
      return (await running())?.length === 0;
    },
    /** Whether the server has our database: true, false, or null when it did not answer. Only "false" is evidence. */
    async databaseExists() {
      const reply = await change("docker", ["exec", "-i", instance.containers[0], ...PSQL_SERVER], { env, input: "SELECT count(*) FROM pg_catalog.pg_database WHERE datname = 'docrelay';", timeout: 30_000 });
      const answer = reply.ok ? reply.stdout.trim() : "";
      return answer === "1" ? true : answer === "0" ? false : null;
    },
    /** Runs SQL as the container's administrator over standard input; the text is never part of an error. */
    async sql(text) {
      const reply = await change("docker", ["exec", "-i", instance.containers[0], ...PSQL], { env, input: text, timeout: 30_000 });
      if (!reply.ok) throw new Stop("A database query failed.", "Run pnpm dev:status; if PostgreSQL is not healthy, run pnpm dev:stop and pnpm dev again.");
      return reply.stdout.trim().split("\n").filter(Boolean).map((line) => line.split("|"));
    },
  });
}
