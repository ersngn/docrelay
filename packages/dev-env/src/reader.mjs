// What `dev:status` may use: queries only.
import { inspectDocker } from "./docker.mjs";
import { processTable } from "./identity.mjs";

export const createReader = (ctx) => ({
  table: () => processTable(ctx),
  /** @param endpoint a recorded local address; without it, the engine that Docker selects at the moment */
  inspectDocker: (endpoint) => inspectDocker({ env: endpoint === undefined ? ctx.env : { DOCKER_HOST: endpoint }, run: ctx.run, instance: ctx.instance }),
});
