// What `dev:status` may use: queries only.
import { inspectDocker } from "./docker.mjs";
import { processTable } from "./identity.mjs";

export const createReader = (ctx) => ({
  table: () => processTable(ctx),
  inspectDocker: () => inspectDocker({ env: ctx.env, run: ctx.run, instance: ctx.instance }),
});
