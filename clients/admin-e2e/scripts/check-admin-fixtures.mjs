#!/usr/bin/env node
/**
 * Guards the admin e2e stubbed payloads against the C# shapes the observatory
 * binds, by KEY NAME (not types, not values).
 *
 * Why this exists: every executed assertion in the admin suite is served by a
 * stubbed `**\/api/**` route. A fixture that drifts from the DTO it stands in
 * for keeps the suite green while the page renders zero-defaults, so the drift
 * is invisible until someone runs the real stack.
 *
 * Four verdicts, and each one is visible in the output:
 *
 *   exact     every key of the DTO is present and no other key is. Both
 *             directions fail.
 *   partial   the fixture deliberately carries a declared SUBSET. It may not
 *             grow or shrink its key set (`keys:` is declared, and a change in
 *             either direction fails), and it may never carry a key the DTO
 *             does not have. The keys it omits are printed, never passed over.
 *   empty     a payload with nothing to compare (`[]`, `{}`, `null`). It can
 *             not drift, but it is counted rather than silently skipped.
 *   not compared  a payload with no C# mirror at all (auth envelopes, 404
 *             bodies, the responsive spec's key-free stubs). Named with the
 *             reason, never counted as checked.
 *
 * A payload is only listed as compared when its map was DERIVED: family → file
 * → the stubbing function that serves it → the DTO the Web client binds for
 * that route. Where a payload mirrors no single DTO it is listed as not
 * compared and the reason names what it does mirror instead.
 *
 * `--self-test` (also run at the end of every normal run) proves the comparison
 * is looking: for each family it deletes a key from a real payload, adds a key
 * the DTO does not have, and shrinks a partial payload, and requires a named
 * failure for each. A guard that cannot be made to fail is decoration.
 *
 *   node scripts/check-admin-fixtures.mjs [--verbose] [--no-self-test]
 */
import { mkdtempSync, readFileSync, readdirSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { dirname, join, relative as relativePath } from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";
import ts from "typescript";

const root = join(dirname(fileURLToPath(import.meta.url)), "..");
const repoRoot = join(root, "..", "..");
const e2eDir = join(root, "e2e");
const verbose = process.argv.includes("--verbose") || process.argv.includes("-v");
const selfTestOnly = process.argv.includes("--self-test");
const selfTestEnabled = selfTestOnly || !process.argv.includes("--no-self-test");

// ---------------------------------------------------------------------------
// The C# side: every DTO type the Web client can bind, by name.
// ---------------------------------------------------------------------------

const dtoSources = [
  { dir: join(repoRoot, "Genelife.Contracts", "Dtos") },
  { file: join(repoRoot, "Genelife.Contracts", "Social", "PlayerPresenceDto.cs") },
  // Not a contract DTO: `/api/simulation/status` has no Contracts type. This web
  // model is the only C# declaration of its shape, so it is the honest mirror.
  { file: join(repoRoot, "Genelife.Web", "Models", "SimulationStatus.cs") }
];

const dtoProperties = loadDtoProperties(dtoSources);
const duplicateDtos = [];

function loadDtoProperties(sources) {
  const types = new Map();
  for (const source of sources) {
    const files = source.dir
      ? readdirSync(source.dir)
          .filter((name) => name.endsWith(".cs"))
          .sort()
          .map((name) => join(source.dir, name))
      : [source.file];
    for (const file of files) {
      for (const [name, keys] of parseCSharpTypes(readFileSync(file, "utf8"))) {
        const existing = types.get(name);
        if (existing && existing.keys.join() !== keys.join()) duplicateDtos.push(name);
        if (!existing) types.set(name, { keys, file: relativePath(repoRoot, file) });
      }
    }
  }
  return types;
}

/**
 * Class and record declarations, with their JSON key names (properties are
 * camelCased exactly as System.Text.Json writes them). Handles the three shapes
 * this repository uses: `class X { public T P { get; set; } }`, positional
 * `record X(T P, ...);` and a positional record with extra `{ get; init; }`
 * members. Anything else (enums, static helpers) simply yields no properties.
 */
function parseCSharpTypes(source) {
  const types = new Map();
  const declaration = /public\s+(?:sealed\s+|abstract\s+|partial\s+|static\s+)*(class|record|struct)\s+(\w+)/g;
  let match;
  while ((match = declaration.exec(source)) !== null) {
    const kind = match[1];
    const name = match[2];
    let index = match.index + match[0].length;
    const names = [];

    const skipSpace = () => {
      while (index < source.length && /\s/.test(source[index])) index += 1;
    };

    skipSpace();
    if (kind === "record" && source[index] === "(") {
      const start = index + 1;
      let depth = 1;
      index += 1;
      while (index < source.length && depth > 0) {
        if (source[index] === "(") depth += 1;
        else if (source[index] === ")") depth -= 1;
        index += 1;
      }
      for (const parameter of splitTopLevel(source.slice(start, index - 1))) {
        const trimmed = parameter.trim();
        if (trimmed) names.push(trimmed.split(/\s+/).pop());
      }
      skipSpace();
    }

    if (source[index] === "{") {
      const start = index + 1;
      let depth = 1;
      index += 1;
      while (index < source.length && depth > 0) {
        if (source[index] === "{") depth += 1;
        else if (source[index] === "}") depth -= 1;
        index += 1;
      }
      const body = source.slice(start, index - 1);
      for (const property of body.matchAll(/public\s+[^\n{};]+?\s+(\w+)\s*\{\s*get;\s*(?:set|init);\s*\}/g)) {
        names.push(property[1]);
      }
    }

    if (names.length > 0) types.set(name, names.map(camelCase));
  }
  return types;
}

/** Split on commas that are not inside (), <>, [] or {}. */
function splitTopLevel(text) {
  const parts = [];
  let depth = 0;
  let current = "";
  for (const character of text) {
    if ("(<[{".includes(character)) depth += 1;
    if (")>]}".includes(character)) depth -= 1;
    if (character === "," && depth === 0) {
      parts.push(current);
      current = "";
    } else {
      current += character;
    }
  }
  parts.push(current);
  return parts;
}

function camelCase(name) {
  return name.charAt(0).toLowerCase() + name.slice(1);
}

// ---------------------------------------------------------------------------
// The families: who serves which payload, and which DTO each payload mirrors.
//
// A `partial` edge declares how many of the DTO's keys that payload carries and
// WHY it is a subset. The count is checked in both directions, so the fixture
// cannot lose a key quietly; the reason is the part a reader has to judge.
// ---------------------------------------------------------------------------

const familySchema = {
  FamilyStatus: {
    traits: "TraitDistributionStatus",
    households: { list: "HouseholdCompositionStatus" },
    projection: "ProjectionStalenessStatus",
    performance: "FamilyPerformanceStatus",
    health: { list: "FamilyHealthCheckStatus" }
  },
  TraitDistributionStatus: { categories: { list: "TraitCategoryStatus" } },
  TraitCategoryStatus: { values: { list: "TraitValueStatus" } },
  FamilyGenosPage: { genoses: { list: "FamilyGenosStatus" } },
  FamilyGenosStatus: { traits: { list: "TraitValueStatus" } },
  FamilyGenosDetailStatus: {
    genos: "FamilyGenosStatus",
    relationships: { list: "FamilyRelationshipStatus" },
    pregnancies: { list: "PregnancyStatusDto" },
    children: { list: "ChildStatusDto" },
    guardianships: { list: "GuardianshipStatusDto" },
    household: "HouseholdCompositionStatus"
  },
  FamilyRelationshipPage: { relationships: { list: "FamilyRelationshipStatus" } },
  AttractionExplanationStatus: { components: { list: "AttractionComponentStatus" } },
  PregnancyPageStatus: { pregnancies: { list: "PregnancyStatusDto" } },
  ChildPageStatus: { children: { list: "ChildStatusDto" } }
};

/**
 * `WorldDataStatus` as served on `/api/data`. The nested objects are separate
 * payloads with their own verdict: the Data page renders a summary of the world
 * and the Players / Lifecycle / Housing pages read their own endpoints
 * (`/api/player`, `/api/lifecycle/overview`, `/api/housing/overview`), which
 * this same guard compares exactly. So the summary subsets stay partial, with
 * the count declared.
 */
const worldDataSchema = {
  genoses: {
    list: "GenosStatus",
    partial: 8,
    why: "the Data page renders name, age, action, stage, tenure and housing per genos; the survival/wallet/appearance fields are bound by the Players and Lifecycle pages from their own reads"
  },
  companies: {
    list: "CompanyStatus",
    partial: 6,
    why: "Data.razor renders name, staff count, balance and solvency; the four cycle money fields are Economy.razor's, off /api/economy/overview"
  },
  offices: {
    list: "OfficeStatus",
    partial: 6,
    why: "Data.razor renders name, company, capacity and staff; openSeats / seatsUsed / operatingCost / isClosed are not bound on that page"
  },
  employees: { list: "EmployeeStatus" },
  jobPostings: { list: "JobPostingStatus" },
  jobApplications: { list: "JobApplicationStatus" },
  openPositions: { list: "OpenPositionStatus" },
  economy: "EconomyStatus",
  housing: {
    type: "HousingStatus",
    partial: 7,
    why: "the Data page's world read carries a housing summary; Housing.razor binds the full HousingStatus off /api/housing/overview, which this guard compares exactly"
  },
  lifecycle: {
    type: "LifecycleStatus",
    partial: 7,
    why: "the Data page's world read carries a population summary; Lifecycle.razor binds the full LifecycleStatus off /api/lifecycle/overview, which this guard compares exactly"
  },
  map: "MapSummaryStatus",
  recentLedger: { list: "LedgerEntryStatus" }
};

const pagesSchema = {
  WorldDataStatus: worldDataSchema,
  EconomyStatus: { health: { list: "EconomyHealthCheckStatus" } },
  HousingStatus: { health: { list: "HousingHealthCheckStatus" } },
  LifecycleOverviewResponse: {
    status: "LifecycleStatus",
    schools: { list: "SchoolStatus" },
    pensions: {
      type: "PensionStatus",
      partial: 0,
      why: "the Life Stages page renders its pension panel off status.* figures; this object is an empty placeholder, so it carries none of PensionStatus and may not start carrying an invented key"
    },
    mortality: { list: "MortalityRecordStatus" },
    populationHistory: { list: "PopulationSnapshotStatus" }
  },
  LifecycleStatus: {
    policy: "StagePolicyStatus",
    immigration: "ImmigrationStatus",
    latestSnapshot: "PopulationSnapshotStatus",
    health: { list: "LifecycleHealthCheckStatus" }
  },
  ConsumptionOverviewStatus: {
    networks: { list: "UtilityNetworkStatus" },
    nutrition: { list: "NutritionBucketStatus" }
  }
};

const mapSchema = {
  WorldDataStatus: {
    ...worldDataSchema,
    genoses: {
      list: "GenosStatus",
      partial: 9,
      why: "the Map page reads this world only for isRunning and the online markers; the full shape is compared exactly on the pages stub"
    },
    economy: {
      type: "EconomyStatus",
      partial: 0,
      why: "empty placeholder: the Map page binds no economy field"
    },
    housing: {
      type: "HousingStatus",
      partial: 0,
      why: "empty placeholder: the Map page binds no housing field"
    },
    lifecycle: {
      type: "LifecycleStatus",
      partial: 0,
      why: "empty placeholder: the Map page binds no lifecycle field"
    }
  },
  MapStatus: {
    buildingList: { list: "MapBuildingStatus" },
    unplaced: { list: "MapUnplacedBuildingStatus" }
  }
};

const socialSchema = {
  SocialAdminOverviewDto: {
    online: { list: "PlayerPresenceDto" },
    venues: { list: "SocialVenueAdminDto" },
    reports: { list: "SocialReportAdminDto" },
    edges: { list: "SocialEdgeAdminDto" },
    requests: { list: "SocialRequestAdminDto" },
    partnershipInvitations: { list: "PlayerRelationshipInvitationAdminDto" },
    moderationActions: { list: "ModerationActionAdminDto" },
    privacy: { list: "SocialPrivacyAdminDto" },
    chatRetention: "ChatRetentionAdminDto"
  }
};

/** Every request the pages stub answers, so the payload comes from the stub itself. */
const pagesRequests = [
  { method: "POST", pathname: "/api/auth/local-admin" },
  { method: "POST", pathname: "/api/auth/token" },
  "/api/simulation/status",
  "/api/data",
  "/api/economy/overview",
  "/api/economy/fiscal",
  "/api/economy/metrics/history",
  "/api/economy/ledger",
  "/api/housing/overview",
  "/api/housing/properties",
  "/api/housing/households",
  "/api/housing/rent-roll",
  "/api/housing/construction",
  "/api/housing/metrics/history",
  "/api/lifecycle/overview",
  "/api/lifecycle/genoses",
  "/api/player",
  "/api/player/lives",
  "/api/player/lives/genos-1",
  "/api/appearance",
  "/api/consumption",
  "/api/consumption/households",
  "/api/consumption/stores",
  "/api/map"
].map((entry) => (typeof entry === "string" ? { method: "GET", pathname: entry } : entry));

const families = [
  {
    name: "family-fixtures.ts",
    file: "e2e/admin/family-fixtures.ts",
    schema: familySchema,
    load: async () => {
      const module = await loadTypeScriptModule(join(e2eDir, "admin", "family-fixtures.ts"));
      return {
        familyOverview: module.familyOverview,
        familyGenos: module.familyGenos,
        familyGenosesPage: module.familyGenosesPage,
        familyGenosDetail: module.familyGenosDetail,
        familyRelationshipsPage: module.familyRelationshipsPage,
        familyAttraction: module.familyAttraction,
        familyPregnanciesPage: module.familyPregnanciesPage,
        familyChildrenPage: module.familyChildrenPage,
        familyGuardianships: module.familyGuardianships
      };
    },
    roots: [
      { label: "familyOverview", dto: "FamilyStatus" },
      { label: "familyGenos", dto: "FamilyGenosStatus" },
      { label: "familyGenosesPage", dto: "FamilyGenosPage" },
      { label: "familyGenosDetail", dto: "FamilyGenosDetailStatus" },
      { label: "familyRelationshipsPage", dto: "FamilyRelationshipPage" },
      { label: "familyAttraction", dto: "AttractionExplanationStatus" },
      { label: "familyPregnanciesPage", dto: "PregnancyPageStatus" },
      { label: "familyChildrenPage", dto: "ChildPageStatus" },
      { label: "familyGuardianships", dto: "GuardianshipStatusDto" }
    ]
  },
  {
    name: "pages-api.ts",
    file: "e2e/admin/pages-api.ts",
    schema: pagesSchema,
    load: () =>
      captureStub({
        file: join(e2eDir, "admin", "pages-api.ts"),
        invoke: async (module, page) => module.mockAdminPagesApi(page),
        requests: pagesRequests
      }),
    roots: [
      { label: "POST /api/auth/local-admin", dto: null, why: "the local-admin token envelope is not a contract DTO" },
      { label: "POST /api/auth/token", dto: null, why: "the token envelope is not a contract DTO" },
      { label: "GET /api/simulation/status", dto: "SimulationStatus" },
      { label: "GET /api/data", dto: "WorldDataStatus" },
      { label: "GET /api/economy/overview", dto: "EconomyStatus" },
      { label: "GET /api/economy/fiscal", dto: "FiscalStatus" },
      { label: "GET /api/economy/metrics/history", dto: "EconomySnapshotStatus" },
      { label: "GET /api/economy/ledger", dto: "LedgerEntryStatus" },
      { label: "GET /api/housing/overview", dto: "HousingStatus" },
      { label: "GET /api/housing/properties", dto: "HousingPropertyStatus" },
      { label: "GET /api/housing/households", dto: "HouseholdStatus" },
      { label: "GET /api/housing/rent-roll", dto: "HousingRentRollStatus" },
      { label: "GET /api/housing/construction", dto: "HousingConstructionStatus" },
      { label: "GET /api/housing/metrics/history", dto: "HousingSnapshotStatus" },
      { label: "GET /api/lifecycle/overview", dto: "LifecycleOverviewResponse" },
      { label: "GET /api/lifecycle/genoses", dto: "GenosLifecycleStatus" },
      { label: "GET /api/player", dto: "PlayerOverviewStatus" },
      { label: "GET /api/player/lives", dto: "PlayerLifePage" },
      {
        label: "GET /api/player/lives/genos-1",
        dto: null,
        why: "the single-life read answers a bare null in this stub, so it carries no field of PlayerLifeStatus"
      },
      { label: "GET /api/appearance", dto: "AppearancePage" },
      { label: "GET /api/consumption", dto: "ConsumptionOverviewStatus" },
      { label: "GET /api/consumption/households", dto: "ConsumptionHouseholdPage" },
      { label: "GET /api/consumption/stores", dto: "ConsumptionStorePage" },
      {
        label: "GET /api/map",
        dto: "MapStatus",
        partial: 3,
        why: "the pages stub only needs a world-less map (hasMap false) to keep the Data page's map card honest; Map.razor's own suite serves the complete MapStatus from map-api.ts, compared exactly below"
      }
    ]
  },
  {
    name: "map-api.ts",
    file: "e2e/admin/map-api.ts",
    schema: mapSchema,
    load: async () => {
      const withWorld = await captureStub({
        file: join(e2eDir, "admin", "map-api.ts"),
        invoke: async (module, page) => module.mockMapApi(page),
        requests: [
          { pathname: "/api/map" },
          { pathname: "/api/data" },
          { pathname: "/api/simulation/status" },
          { pathname: "/api/map/create", method: "POST" },
          { pathname: "/api/nope" }
        ]
      });
      const withoutWorld = await captureStub({
        file: join(e2eDir, "admin", "map-api.ts"),
        invoke: async (module, page) => module.mockMapApi(page, { hasMap: false }),
        requests: [{ pathname: "/api/map" }]
      });
      return {
        ...withWorld,
        "GET /api/map (hasMap=false)": withoutWorld["GET /api/map"]
      };
    },
    roots: [
      { label: "GET /api/map", dto: "MapStatus" },
      { label: "GET /api/map (hasMap=false)", dto: "MapStatus" },
      { label: "GET /api/data", dto: "WorldDataStatus" },
      { label: "GET /api/simulation/status", dto: "SimulationStatus" },
      { label: "POST /api/map/create", dto: "CreateMapResult" },
      { label: "GET /api/nope", dto: null, why: "the stub's own unmocked 404 body ({error, pathname}) is not a DTO" }
    ]
  },
  {
    name: "social-fixtures.ts",
    file: "e2e/admin/social-fixtures.ts",
    schema: socialSchema,
    load: async () => {
      const module = await loadTypeScriptModule(join(e2eDir, "admin", "social-fixtures.ts"));
      return { socialAdminOverview: module.socialAdminOverview };
    },
    roots: [{ label: "socialAdminOverview", dto: "SocialAdminOverviewDto" }]
  }
];

/** Stub files that take their payloads from a checked fixture module, or ARE a checked stub. */
const guardedStubFiles = new Set([
  "admin/pages-api.ts",
  "admin/map-api.ts",
  "admin/family-api.ts",
  "admin/family.spec.ts",
  "admin/social.spec.ts"
]);

// ---------------------------------------------------------------------------
// Comparison
// ---------------------------------------------------------------------------

/**
 * Compares one payload node against one DTO. Returns the verdict for the node
 * and pushes any failure into `failures`. `edge` is the schema entry that led
 * here (undefined at a root), and carries the declared subset count.
 */
function compareNode(value, typeName, label, edge, schema, failures, nodes) {
  const node = (fields) => {
    const entry = { label, typeName, ...fields };
    nodes.push(entry);
    return entry;
  };

  const dto = dtoProperties.get(typeName);
  if (dto === undefined) {
    failures.push(`${label}: unknown C# DTO ${typeName}`);
    return node({ verdict: "unknown" });
  }

  if (Array.isArray(value)) {
    if (value.length === 0) return node({ verdict: "empty" });
    // One row per list, not per element: the verdict is the worst element's,
    // and a failure message keeps its own `[i]` index.
    const elements = [];
    value.forEach((item, index) =>
      compareNode(item, typeName, `${label}[${index}]`, edge, schema, failures, elements)
    );
    const worst = elements.find((entry) => entry.verdict !== "exact") ?? elements[0];
    return node({ ...worst, label, elements: value.length });
  }

  if (value === null || value === undefined) return node({ verdict: "empty" });
  if (typeof value !== "object") {
    failures.push(`${label}: expected an object for ${typeName}`);
    return node({ verdict: "invalid" });
  }

  const actual = Object.keys(value);
  const missing = dto.keys.filter((key) => !actual.includes(key));
  const extra = actual.filter((key) => !dto.keys.includes(key));

  if (extra.length > 0) {
    failures.push(`${label} (${typeName}): missing [], extra [${extra.join(", ")}]`);
  }

  if (edge?.partial === undefined) {
    if (missing.length > 0) {
      failures.push(`${label} (${typeName}): missing [${missing.join(", ")}], extra []`);
    }
  } else if (actual.length !== edge.partial) {
    failures.push(
      `${label} (${typeName}): declared ${edge.partial} of ${dto.keys.length} keys and now carries ` +
        `${actual.length} — a partial payload may not change its key set quietly. Reason it was a ` +
        `subset: ${edge.why}`
    );
  }

  // An empty object is still a declared shape when an edge declares it: a
  // placeholder carrying 0 of the DTO's keys is a gap worth printing, not a
  // payload with nothing to say.
  if (actual.length === 0 && edge?.partial === undefined) return node({ verdict: "empty" });
  const verdict = node({
    verdict: edge?.partial === undefined ? "exact" : "partial",
    carried: actual.length,
    total: dto.keys.length,
    omitted: missing,
    why: edge?.why
  });

  for (const [key, nested] of Object.entries(schema[typeName] ?? {})) {
    if (!(key in value)) continue;
    const nestedEdge = typeof nested === "string" ? { type: nested } : nested;
    compareNode(
      value[key],
      nestedEdge.type ?? nestedEdge.list,
      `${label}.${key}`,
      nestedEdge,
      schema,
      failures,
      nodes
    );
  }

  return verdict;
}

/** Runs one family's roots over one payload map. Pure, so the self-test can mutate a clone. */
function evaluate(family, payloads) {
  const failures = [];
  const nodes = [];
  for (const root of family.roots) {
    const payload = payloads[root.label];
    if (payload === undefined) {
      failures.push(`${root.label}: the stub answered nothing for this request`);
      continue;
    }
    if (root.dto === null) {
      nodes.push({ label: root.label, typeName: null, verdict: "not compared", why: root.why });
      continue;
    }
    const edge =
      root.partial === undefined ? undefined : { type: root.dto, partial: root.partial, why: root.why };
    compareNode(payload, root.dto, root.label, edge, family.schema, failures, nodes);
  }
  return { failures, nodes };
}

// ---------------------------------------------------------------------------
// Payload capture: run the real stub and read what it would answer.
//
// The payload constants in pages-api.ts / map-api.ts are module-private and the
// response table is the thing that decides what a request returns, so the guard
// asks the stub instead of re-declaring it: a fake Page captures the route
// handler, each request below is replayed through it, and the fulfilled JSON is
// what gets compared. The guard therefore checks what the suite is served, not
// a second copy of it.
// ---------------------------------------------------------------------------

async function captureStub({ file, invoke, requests }) {
  const module = await loadTypeScriptModule(file);
  const routes = [];
  const page = { route: async (pattern, handler) => routes.push({ pattern, handler }) };
  await invoke(module, page);

  const api = routes.find((route) => route.pattern === "**/api/**");
  if (api === undefined) throw new Error(`${relativePath(root, file)} registers no **/api/** route`);

  const payloads = {};
  for (const request of requests) {
    const method = request.method ?? "GET";
    const pathname = request.pathname;
    const fulfilled = [];
    const replay = {
      url: () => `http://admin.e2e${request.url ?? pathname}`,
      method: () => method,
      postDataJSON: () => undefined,
      postData: () => undefined
    };
    await api.handler({ request: () => replay, fulfill: async (options) => fulfilled.push(options) });
    if (fulfilled.length !== 1) {
      throw new Error(`${method} ${pathname}: ${relativePath(root, file)} answered ${fulfilled.length} times`);
    }
    const { json, body } = fulfilled[0];
    payloads[`${method} ${pathname}`] = json !== undefined ? json : parseJsonBody(body);
  }
  return payloads;
}

function parseJsonBody(body) {
  if (typeof body !== "string" || body.length === 0) return null;
  try {
    return JSON.parse(body);
  } catch {
    return body;
  }
}

async function loadTypeScriptModule(filePath) {
  const source = readFileSync(filePath, "utf8");
  const { outputText } = ts.transpileModule(source, {
    compilerOptions: { module: ts.ModuleKind.ESNext, target: ts.ScriptTarget.ES2022 },
    fileName: filePath
  });
  const tempDir = mkdtempSync(join(tmpdir(), "genelife-admin-fixtures-"));
  try {
    const tempFile = join(tempDir, "payload.mjs");
    writeFileSync(tempFile, outputText);
    return await import(pathToFileURL(tempFile).href);
  } finally {
    rmSync(tempDir, { recursive: true, force: true });
  }
}

// ---------------------------------------------------------------------------
// Run
// ---------------------------------------------------------------------------

let selfTestDetail = [];
const loaded = [];
const failures = [];
const report = [];

for (const family of families) {
  let payloads;
  try {
    payloads = await family.load();
  } catch (error) {
    failures.push(`${family.file}: could not load the stub's payloads — ${error.message}`);
    continue;
  }
  const result = evaluate(family, payloads);
  failures.push(...result.failures.map((failure) => `${family.file}: ${failure}`));
  loaded.push({ family, payloads, nodes: result.nodes });

  const count = (verdict) => result.nodes.filter((node) => node.verdict === verdict).length;
  report.push(
    `  ${family.name} — ${family.roots.length} request${family.roots.length === 1 ? "" : "s"}, ` +
      `${result.nodes.length} payload shapes: ` +
      `${count("exact")} exact · ${count("partial")} partial · ${count("empty")} empty · ` +
      `${count("not compared")} not compared`
  );
  for (const node of result.nodes) {
    if (node.verdict === "partial") {
      report.push(
        `    partial  ${node.label} (${node.typeName}) ${node.carried}/${node.total} keys — ${node.why}` +
          (verbose ? `\n             omits: ${node.omitted.join(", ")}` : "")
      );
    } else if (node.verdict === "not compared") {
      report.push(`    not compared  ${node.label} — ${node.why}`);
    } else if (node.verdict === "empty" && verbose) {
      report.push(`    empty  ${node.label} (${node.typeName ?? "no DTO"}) — nothing to compare`);
    }
  }
}

// The control runs on the payloads that were just loaded, so it proves this run's
// comparison is looking at real fixtures rather than a synthetic copy.
const selfTest = selfTestEnabled ? runSelfTest() : null;
const unguardedFiles = stubbingFilesOutsideTheCheckedFamilies();
const dtoTypesUsed = new Set(
  families.flatMap((family) => family.roots.map((root) => root.dto)).filter((dto) => dto !== null)
);

if (failures.length > 0) {
  console.error("Admin fixtures do not match the C# DTOs:");
  for (const failure of failures) console.error(`  - ${failure}`);
  console.error(
    "Fix the fixture to match the DTO, or — if the payload is deliberately a subset — declare the " +
      "subset (and the reason) on its edge in clients/admin-e2e/scripts/check-admin-fixtures.mjs."
  );
  process.exitCode = 1;
} else {
  console.info(
    `Admin fixtures: ${families.length} payload files checked by key name (not types, not values) ` +
      `against ${dtoTypesUsed.size} C# DTO types from Genelife.Contracts/Dtos ` +
      `(+ Genelife.Web/Models/SimulationStatus.cs, the only declared shape for api/simulation/status).`
  );
  for (const line of report) console.info(line);
  console.info(
    `A partial payload is a declared subset: its key count is checked in both directions and an ` +
      `invented key fails; the keys it omits are not checked against the DTO.`
  );
  console.info(
    unguardedFiles.length === 0
      ? "No other admin fixture family exists in this tree."
      : `Not shape-checked here: ${unguardedFiles.map((entry) => `${entry.file} (${entry.why})`).join("; ")}.`
  );
  if (selfTest !== null) console.info(`Self-test: ${selfTest}`);
}

if (selfTestOnly) {
  // `--self-test`: the control report on its own, one line per mutation with the
  // failure it produced. This is the answer to "prove the check can fail".
  for (const note of selfTestDetail) {
    for (const control of note.controls) {
      console.info(`control ${note.family}: ${control.name}`);
      console.info(`  named failure: ${control.evidence}`);
    }
  }
  if (failures.length > 0) {
    console.error("(the fixtures themselves are red — run without --self-test for the list)");
  }
}

if (duplicateDtos.length > 0) {
  console.error(`Two different C# shapes share a type name: ${[...new Set(duplicateDtos)].join(", ")}`);
  process.exitCode = 1;
}

/**
 * The stubbing files NOT covered by a checked family. Mechanical, not a list:
 * a file stubs when it registers a `page.route(`, and it is covered when it is
 * one of the checked stubs or takes its payloads from a checked fixture module.
 */
function stubbingFilesOutsideTheCheckedFamilies() {
  const unguarded = [];
  for (const file of stubbingFiles()) {
    const relative = relativePath(e2eDir, file).replaceAll("\\", "/");
    if (guardedStubFiles.has(relative)) continue;
    const source = readFileSync(file, "utf8");
    const importsCheckedFixtures = [...source.matchAll(/from\s+"(\.\/[^"]+)"/g)].some((match) =>
      guardedStubFiles.has(match[1].replace("./", ""))
    );
    if (importsCheckedFixtures) continue;
    unguarded.push({ file: `e2e/${relative}`, why: whyUnguarded(relative) });
  }
  return unguarded;
}

function stubbingFiles() {
  const found = [];
  const walk = (directory) => {
    for (const entry of readdirSync(directory, { withFileTypes: true })) {
      const path = join(directory, entry.name);
      if (entry.isDirectory()) {
        if (entry.name === "node_modules") continue;
        walk(path);
      } else if (entry.name.endsWith(".ts") && readFileSync(path, "utf8").includes("page.route(")) {
        found.push(path);
      }
    }
  };
  walk(e2eDir);
  return found.sort();
}

function whyUnguarded(relative) {
  if (relative.startsWith("admin-visual/")) {
    return "the visual baseline's own fixtures, run by playwright.admin-visual.config.ts, not by this check";
  }
  if (relative === "admin/responsive-api.ts") {
    return "answers a bare {} / [] for every endpoint by design (keys are not modelled), so no payload mirrors a DTO";
  }
  return "no checked family claims it";
}

// ---------------------------------------------------------------------------
// The control: prove the comparison can fail, per family, on real payloads.
//
// Three mutations per family, each run through the same `evaluate` the real
// verdict uses. If any mutation comes back clean, the guard is decoration and
// says so instead of printing a green summary.
// ---------------------------------------------------------------------------

function runSelfTest() {
  const notes = [];
  const broken = [];
  for (const { family, payloads } of loaded) {
    const controls = [
      controlMissingKey(family, payloads),
      controlExtraKey(family, payloads),
      controlPartialShrink(family, payloads)
    ].filter(Boolean);
    const silent = controls.filter((control) => !control.detected);
    if (silent.length > 0) {
      broken.push(
        ...silent.map(
          (control) => `${family.file}: control "${control.name}" produced no failure — the comparison is not looking`
        )
      );
      continue;
    }
    notes.push({ family: family.name, controls });
  }
  if (broken.length > 0) {
    console.error("The fixture guard could not be made to fail:");
    for (const line of broken) console.error(`  - ${line}`);
    process.exitCode = 1;
    return null;
  }
  const all = notes.flatMap((note) => note.controls);
  const kinds = (needle) => notes.filter((note) => note.controls.some((control) => control.name.includes(needle))).length;
  const summary =
    `${notes.length} families, ${all.length} controls, each produced a named failure: ` +
    `a deleted key failed in ${kinds("delete")}, an unknown key in ${kinds('"__notAField__"')}, ` +
    `a shrunken declared subset in ${kinds("shrink")} (only a family with a declared subset can run that one).`;
  selfTestDetail = notes;
  return summary;
}

function controlMissingKey(family, payloads) {
  const root = family.roots.find(
    (candidate) =>
      candidate.dto !== null &&
      candidate.partial === undefined &&
      isPlainObject(payloads[candidate.label]) &&
      dtoProperties.get(candidate.dto)?.keys.some((key) => key in payloads[candidate.label])
  );
  if (root === undefined) return null;
  const key = dtoProperties.get(root.dto).keys.find((candidate) => candidate in payloads[root.label]);
  const clone = structuredClone(payloads);
  clone[root.label] = { ...clone[root.label] };
  delete clone[root.label][key];
  const { failures } = evaluate(family, clone);
  const evidence = failures.find((failure) => failure.includes("missing [") && failure.includes(key));
  return { name: `delete "${key}" from ${root.label}`, detected: evidence !== undefined, evidence };
}

function controlExtraKey(family, payloads) {
  const root = family.roots.find((candidate) => candidate.dto !== null && isPlainObject(payloads[candidate.label]));
  if (root === undefined) return null;
  const clone = structuredClone(payloads);
  clone[root.label] = { ...clone[root.label], __notAField__: 0 };
  const { failures } = evaluate(family, clone);
  const evidence = failures.find((failure) => failure.includes("extra [__notAField__]"));
  return { name: `add "__notAField__" to ${root.label}`, detected: evidence !== undefined, evidence };
}

function controlPartialShrink(family, payloads) {
  const root = family.roots.find(
    (candidate) =>
      candidate.dto !== null &&
      candidate.partial !== undefined &&
      candidate.partial > 0 &&
      isPlainObject(payloads[candidate.label])
  );
  if (root === undefined) return null;
  const [key] = Object.keys(payloads[root.label]);
  const clone = structuredClone(payloads);
  clone[root.label] = { ...clone[root.label] };
  delete clone[root.label][key];
  const { failures } = evaluate(family, clone);
  const evidence = failures.find(
    (failure) => failure.includes("declared ") && failure.includes("keys and now carries")
  );
  return { name: `shrink the declared subset ${root.label}`, detected: evidence !== undefined, evidence };
}

function isPlainObject(value) {
  return value !== null && typeof value === "object" && !Array.isArray(value);
}
