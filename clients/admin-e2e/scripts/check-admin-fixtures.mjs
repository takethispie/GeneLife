#!/usr/bin/env node
import { mkdtempSync, readFileSync, readdirSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { dirname, join } from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";
import ts from "typescript";

const root = join(dirname(fileURLToPath(import.meta.url)), "..");
const dtoPath = join(root, "..", "..", "Genelife.Contracts", "Dtos", "FamilyStatus.cs");
const fixturesPath = join(root, "e2e", "admin", "family-fixtures.ts");

const dtoProperties = parseDtoProperties(readFileSync(dtoPath, "utf8"));

const schema = {
  FamilyStatus: {
    traits: "TraitDistributionStatus",
    households: ["HouseholdCompositionStatus"],
    projection: "ProjectionStalenessStatus",
    performance: "FamilyPerformanceStatus",
    health: ["FamilyHealthCheckStatus"]
  },
  TraitDistributionStatus: {
    categories: ["TraitCategoryStatus"]
  },
  TraitCategoryStatus: {
    values: ["TraitValueStatus"]
  },
  FamilyGenosPage: {
    genoses: ["FamilyGenosStatus"]
  },
  FamilyGenosStatus: {
    traits: ["TraitValueStatus"]
  },
  FamilyGenosDetailStatus: {
    genos: "FamilyGenosStatus",
    relationships: ["FamilyRelationshipStatus"],
    pregnancies: ["PregnancyStatusDto"],
    children: ["ChildStatusDto"],
    guardianships: ["GuardianshipStatusDto"],
    household: "HouseholdCompositionStatus"
  },
  FamilyRelationshipPage: {
    relationships: ["FamilyRelationshipStatus"]
  },
  AttractionExplanationStatus: {
    components: ["AttractionComponentStatus"]
  },
  PregnancyPageStatus: {
    pregnancies: ["PregnancyStatusDto"]
  },
  ChildPageStatus: {
    children: ["ChildStatusDto"]
  }
};

const fixtures = await loadFixtures(fixturesPath);
const failures = [];

const checks = [
  [fixtures.familyOverview, "FamilyStatus", "familyOverview"],
  [fixtures.familyGenos, "FamilyGenosStatus", "familyGenos"],
  [fixtures.familyGenosesPage, "FamilyGenosPage", "familyGenosesPage"],
  [fixtures.familyGenosDetail, "FamilyGenosDetailStatus", "familyGenosDetail"],
  [fixtures.familyRelationshipsPage, "FamilyRelationshipPage", "familyRelationshipsPage"],
  [fixtures.familyAttraction, "AttractionExplanationStatus", "familyAttraction"],
  [fixtures.familyPregnanciesPage, "PregnancyPageStatus", "familyPregnanciesPage"],
  [fixtures.familyChildrenPage, "ChildPageStatus", "familyChildrenPage"],
  [fixtures.familyGuardianships, "GuardianshipStatusDto", "familyGuardianships"]
];

for (const [value, typeName, path] of checks) {
  compareFixture(value, typeName, path);
}

if (failures.length > 0) {
  console.error("Admin family fixtures do not match the C# DTOs:");
  for (const failure of failures) console.error(`  - ${failure}`);
  console.error("Update clients/admin-e2e/e2e/admin/family-fixtures.ts to match FamilyStatus.cs.");
  process.exitCode = 1;
} else {
  // The scope has to be true in the output, not only in the header comment: a
  // reader who sees "20 DTO shapes" will otherwise take it for the whole admin
  // surface. Both halves are derived from the tree, so a sixth fixture family
  // names itself here the day it is added, without anyone updating this line.
  const unguarded = stubbingFilesOutsideTheGuardedFamily();
  console.info(
    `Admin fixtures: FAMILY ONLY — ${dtoProperties.size} C# DTO types in e2e/admin/family-fixtures.ts ` +
      `checked against Genelife.Contracts/Dtos/FamilyStatus.cs, by key name (not types, not values).`
  );
  console.info(
    unguarded.length === 0
      ? "No other admin fixture family exists in this tree."
      : `Not shape-checked here (own stubbed payloads, never compared to a C# DTO): ${unguarded.join(", ")}.`
  );
}

/**
 * The stub files that carry their own payloads and are therefore NOT guarded by
 * this script. Mechanical, not a list: a file stubs when it calls `page.route(`,
 * and it is guarded when it takes its payloads from `family-fixtures`.
 */
function stubbingFilesOutsideTheGuardedFamily() {
  const adminDir = join(root, "e2e", "admin");
  return readdirSync(adminDir)
    .filter((name) => name.endsWith(".ts"))
    .filter((name) => {
      const source = readFileSync(join(adminDir, name), "utf8");
      return source.includes("page.route(") && !source.includes("from \"./family-fixtures\"");
    })
    .sort();
}

function parseDtoProperties(source) {
  const classes = new Map();
  const classPattern = /public sealed class (\w+)\s*\{/g;
  let match;
  while ((match = classPattern.exec(source)) !== null) {
    const name = match[1];
    const start = match.index + match[0].length;
    const next = source.indexOf("public sealed class ", start);
    const body = source.slice(start, next === -1 ? source.length : next);
    const properties = [
      ...body.matchAll(/public\s+[^\n{}]+?\s+(\w+)\s*\{\s*get;\s*set;\s*\}/g)
    ].map((property) => camelCase(property[1]));
    classes.set(name, properties);
  }
  return classes;
}

function camelCase(name) {
  return name.charAt(0).toLowerCase() + name.slice(1);
}

async function loadFixtures(filePath) {
  const source = readFileSync(filePath, "utf8");
  const { outputText } = ts.transpileModule(source, {
    compilerOptions: {
      module: ts.ModuleKind.ESNext,
      target: ts.ScriptTarget.ES2022
    },
    fileName: "family-fixtures.ts"
  });
  const tempDir = mkdtempSync(join(tmpdir(), "genelife-admin-fixtures-"));
  try {
    const tempFile = join(tempDir, "family-fixtures.mjs");
    writeFileSync(tempFile, outputText);
    return await import(pathToFileURL(tempFile).href);
  } finally {
    rmSync(tempDir, { recursive: true, force: true });
  }
}

function compareFixture(value, typeName, path) {
  if (Array.isArray(value)) {
    value.forEach((item, index) => compareFixture(item, typeName, `${path}[${index}]`));
    return;
  }
  if (value === null || typeof value !== "object") {
    failures.push(`${path}: expected an object for ${typeName}`);
    return;
  }

  const expected = dtoProperties.get(typeName);
  if (expected === undefined) {
    failures.push(`${path}: unknown C# DTO ${typeName}`);
    return;
  }

  const actual = Object.keys(value);
  const missing = expected.filter((key) => !actual.includes(key));
  const extra = actual.filter((key) => !expected.includes(key));
  if (missing.length > 0 || extra.length > 0) {
    failures.push(
      `${path} (${typeName}): missing [${missing.join(", ")}], extra [${extra.join(", ")}]`
    );
  }

  for (const [key, nestedType] of Object.entries(schema[typeName] ?? {})) {
    if (!(key in value)) continue;
    const nestedValue = value[key];
    if (Array.isArray(nestedType)) {
      compareFixture(nestedValue, nestedType[0], `${path}.${key}`);
    } else {
      compareFixture(nestedValue, nestedType, `${path}.${key}`);
    }
  }
}
