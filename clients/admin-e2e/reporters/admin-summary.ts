import type {
  FullResult,
  Reporter,
  TestCase,
  TestResult
} from "@playwright/test/reporter";

/**
 * Prints the admin suite's verdict where a reader actually stops reading — the
 * summary — instead of leaving it in the per-test list.
 *
 * Playwright's own summary says "68 passed, 5 skipped", which reads as a green
 * wire contract. It is not one: every executed assertion in this suite is
 * served by a stubbed `**\/api/**` route, and the single test that would touch
 * the real API (`e2e/admin/live-v5.spec.ts`) only runs when `E2E_ADMIN_LIVE=1`.
 * So the one test that could disagree with the fixtures is the one that is
 * skipped, and this reporter says so on the line people read.
 *
 * Nothing here is inferred from a hardcoded list of test titles: a skip is
 * treated as environment-gated when its own skip reason names an environment
 * variable (that is what `test.skip(cond, "Set E2E_ADMIN_LIVE=1 …")` means),
 * and as conditional routing otherwise — the viewport tests that each run in
 * the project that owns their viewport.
 *
 * The reporter only prints. It never changes the exit code or the test counts.
 */

const ENV_VAR = /\b([A-Z][A-Z0-9_]{2,})\s*=/g;

export default class AdminSummaryReporter implements Reporter {
  private passed = 0;
  private failed = 0;
  private skipped: { title: string; file: string }[] = [];

  /** Tests whose own skip reason names an env var, i.e. the ones wired to the real stack. */
  private liveWire: { title: string; file: string; outcome: string; reason: string }[] = [];

  onTestEnd(test: TestCase, result: TestResult): void {
    const reason = (test.annotations.find((annotation) => annotation.type === "skip")?.description ?? "");
    if (envVarsNamedIn(reason).length > 0) {
      const parts = test.titlePath();
      this.liveWire.push({
        title: [parts[0], ...parts.slice(2)].filter(Boolean).join(" › "),
        file: relative(test.location.file),
        outcome: result.status,
        reason
      });
    }

    switch (result.status) {
      case "passed":
        this.passed += 1;
        return;
      case "skipped": {
        const annotations = test.annotations.filter((annotation) => annotation.type === "skip");
        const reason =
          annotations.map((annotation) => annotation.description ?? "").find(Boolean) ?? "";
        const parts = test.titlePath();
        this.skipped.push({
          // [project, file, describe…, title]; the file is printed separately.
          title: [parts[0], ...parts.slice(2)].filter(Boolean).join(" › "),
          file: relative(test.location.file)
        });
        return;
      }
      default:
        // failed | timedOut | interrupted. The list reporter details them; we
        // only need them in the count so the line cannot read as healthy.
        this.failed += 1;
    }
  }

  onEnd(result: FullResult): void {
    // A reporting bug must never change a suite's verdict: swallow, but loudly.
    try {
      this.print(result);
    } catch (error) {
      console.error("admin-e2e summary reporter failed — the suite's own result stands:", error);
    }
  }

  private print(result: FullResult): void {
    const envGated = this.liveWire.filter((test) => test.outcome === "skipped");
    const liveRan = this.liveWire.filter((test) => test.outcome === "passed");
    const routed = this.skipped.length - envGated.length;
    const total = this.passed + this.failed + this.skipped.length;
    const verdict = this.failed > 0 || result.status !== "passed" ? "FAIL" : "pass";
    const out: string[] = [];

    out.push("");
    out.push(
      `admin-e2e summary — ${verdict}: ${this.passed} passed · ${this.failed} failed · ` +
        `${this.skipped.length} skipped · ${total} test${total === 1 ? "" : "s"} (exit status: ${result.status})`
    );

    if (this.failed > 0) {
      out.push("  failing tests are listed above; this run is not evidence about the wire either way.");
    }

    if (envGated.length > 0) {
      out.push(
        `  NOT a live-wire result: ${envGated.length === 1 ? "the only test that would touch" : `the only ${envGated.length} tests that would touch`} ` +
          `${envGated.length === 1 ? "the real API is" : "the real API are"} skipped in this run:`
      );
      for (const note of envGated) {
        out.push(`    · ${note.title}  (${note.file})`);
        out.push(`      skipped because: "${note.reason}"`);
        out.push(`      needs: ${envVarsNamedIn(note.reason).join(", ")} — not set in this run`);
      }
    } else if (liveRan.length > 0) {
      for (const test of liveRan) {
        out.push(`  live-wire result: this test ran against the real API — ${test.title} (${test.file})`);
      }
    } else {
      // No env-gated test was collected at all: a filtered subset, or a run
      // where the only red/green came from stubbed fixtures. Never claim the
      // wire was exercised just because nothing was skipped.
      out.push(
        "  this run collected no test wired to the real API, so it says nothing about the wire — " +
          "green or red here is about the stubbed fixtures and the rendering above them."
      );
    }

    if (routed > 0) {
      out.push(
        `  ${routed} conditional skip(s): each of these tests runs in the project that owns its ` +
          `viewport (admin-tablet / admin-phone), so the behaviour is executed elsewhere in this run.`
      );
    }

    out.push(
      "  Every executed page assertion above ran against stubbed **/api/** fixtures: this proves the " +
        "Blazor observatory renders and lays out given fixture-shaped JSON, not that the API returns " +
        "that shape. `npm run check:admin-fixtures` is the only guard on fixture drift — read its own " +
        "output for which fixture families it covers."
    );
    out.push("");

    console.log(joinLines(out));
  }
}

function relative(file: string): string {
  const index = file.lastIndexOf("clients/admin-e2e/");
  return index === -1 ? file : file.slice(index + "clients/admin-e2e/".length);
}

/** The environment variables a skip reason names, e.g. "Set E2E_ADMIN_LIVE=1 …" -> ["E2E_ADMIN_LIVE"]. */
function envVarsNamedIn(reason: string): string[] {
  return [...reason.matchAll(ENV_VAR)].map((match) => match[1]);
}

function joinLines(lines: string[]): string {
  return lines.join("\n");
}
