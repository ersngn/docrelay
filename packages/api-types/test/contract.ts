// Compile-time contract checks (API-24 "typed client compiles"). Run by `pnpm typecheck`; nothing executes.
import type { components, operations, paths } from "../src/schema";

type Schemas = components["schemas"];

// Problem Details: required members and exact shape (ADR-014 §3).
const problem: Schemas["Problem"] = {
  type: "urn:docrelay:problem:version-mismatch",
  title: "Resource changed; reload and retry.",
  status: 412,
  code: "VERSION_MISMATCH",
  traceId: "0af7651916cd43dd8448eb211c80319c",
  errors: [{ field: "name", code: "TOO_LONG", message: "The value is too long." }],
};
// @ts-expect-error traceId is required on every problem
const missingTrace: Schemas["Problem"] = { type: "urn:x", title: "t", status: 400, code: "VALIDATION_FAILED" };
// @ts-expect-error no extension members beyond the contract
const extended: Schemas["Problem"] = { ...problem, stack: "never" };

// Enums are snake_case wire values only.
const status: Schemas["CollectionStatus"] = "draft";
const review: Schemas["RequirementStatus"] = "ready_for_review";
// @ts-expect-error CLR-style names are not wire values
const wrongCase: Schemas["CollectionStatus"] = "Draft";

// int64 versions travel as decimal strings (JS precision).
type WorkspaceVersion = Schemas["WorkspaceView"]["version"];
const version: WorkspaceVersion = "9007199254740993";
// @ts-expect-error numbers would lose precision
const numericVersion: WorkspaceVersion = 9007199254740993;

// Operations and paths resolve by contract names.
type GetCollection = operations["getCollection"];
type CollectionPath = paths["/workspaces/{workspaceId}/collections/{collectionId}"];
const operationExists: GetCollection extends object ? true : false = true;
const pathExists: CollectionPath["get"] extends GetCollection ? true : false = true;

export const contractSamples = [problem, missingTrace, extended, status, review, wrongCase, version, numericVersion, operationExists, pathExists];
