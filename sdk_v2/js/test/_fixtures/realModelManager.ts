// Real-model fixture for v2 SDK integration tests that need an actual loaded
// inference session (model lifecycle, chat session, eventual streaming).
//
// Gated by the FOUNDRY_TEST_DATA_DIR environment variable, mirroring the C++
// SDK's SharedTestEnv pattern (see cpp-testing.instructions.md). When the
// env var is not set, tests must skip via `describe.skipIf(!haveTestModelCache)`
// rather than fail.
//
// CI policy: if running under CI (TF_BUILD or CI env var) AND the selected
// model is not already on-disk in the cache, tests skip instead of triggering
// a multi-gigabyte download. Local devs implicitly opt into downloads simply
// by setting FOUNDRY_TEST_DATA_DIR.
import { existsSync, readdirSync, statSync } from "node:fs";
import { join } from "node:path";

import type { Catalog } from "../../src/catalog.js";
import { FoundryLocalManager } from "../../src/foundryLocalManager.js";
import type { IModel } from "../../src/imodel.js";
import { ModelInfoStringProperty, MutableModelInfo } from "../../src/modelInfo.js";
import { CatalogType } from "../../src/types.js";

const envCache = process.env.FOUNDRY_TEST_DATA_DIR;
const cacheDirExists =
  envCache !== undefined && envCache.length > 0 && existsSync(envCache) && statSync(envCache).isDirectory();

/**
 * True iff `FOUNDRY_TEST_DATA_DIR` is set and points at a real directory.
 * Tests should gate on this via `describe.skipIf(!haveTestModelCache)`.
 */
export const haveTestModelCache: boolean = cacheDirExists;

export const testModelCacheDiagnostic = haveTestModelCache
  ? `[v2 SDK real-model tests] using cache dir ${envCache}`
  : "[v2 SDK real-model tests] SKIPPED — FOUNDRY_TEST_DATA_DIR is not set or does not exist";

const isCi: boolean = process.env.CI !== undefined || process.env.TF_BUILD !== undefined;

export interface RealModelManagerOptions {
  /** Override the appName. Defaults to a fixed test id. */
  readonly appName?: string;
  /**
   * Catalog task to filter on when picking a fallback model. Defaults to
   * "chat-completion".
   */
  readonly task?: string;
  /**
   * Preferred public model alias, name, or full variant ID. Staged packages take precedence when available.
   * Otherwise, a catalog match wins over the smallest-by-task fallback. Defaults to "qwen2.5-0.5b".
   */
  readonly namePreference?: string;
  /**
   * Whether to load the selected model before returning. Defaults to true.
   * Set false when a test needs to exercise the explicit caller-owned model
   * lifecycle itself.
   */
  readonly loadModel?: boolean;
}

export interface RealModelManagerFixture {
  readonly manager: FoundryLocalManager;
  readonly catalog: Catalog;
  readonly model: IModel;
}

/**
 * Build a Manager pointed at `FOUNDRY_TEST_DATA_DIR`, pick a small chat
 * model, ensure it is on disk + loaded, and return the fixture. The caller
 * passes the returned fixture to {@link teardownRealModelManager}.
 *
 * Throws (rather than skips) if {@link haveTestModelCache} is false — callers
 * must gate the `describe` block themselves.
 */
export async function setupRealModelManager(opts: RealModelManagerOptions = {}): Promise<RealModelManagerFixture> {
  if (!haveTestModelCache || envCache === undefined) {
    throw new Error(
      "setupRealModelManager called without FOUNDRY_TEST_DATA_DIR — gate the describe with `skipIf(!haveTestModelCache)`",
    );
  }

  const manager = FoundryLocalManager.create({
    appName: opts.appName ?? "foundry-local-js-sdk-v2-real-tests",
    modelCacheDir: envCache,
  });
  try {
    let catalog = manager.catalog;
    const namePref = opts.namePreference ?? "qwen2.5-0.5b";

    let model: IModel | undefined;

    // Use the same real packages staged by fetch-models-from-artifacts-feed.yml, without a live catalog dependency.
    const staged = await registerStagedModel(manager, opts.task ?? "chat-completion", namePref);
    if (staged !== undefined) {
      catalog = staged.catalog;
      model = staged.model;
    }

    // Preference 1: exact name / alias hit (V1 throws on miss, so swallow).
    if (model === undefined) {
      try {
        const exact = namePref.includes(":")
          ? await catalog.getModelVariant(namePref)
          : await catalog.getModel(namePref);
        model = exact.info.deviceType === "CPU" ? exact : undefined;
      } catch {
        model = undefined;
      }
    }

    // Preference 1b: catalog entries often carry a `-N` version suffix
    // (e.g. `nemotron-speech-streaming-en-0.6b-generic-cpu-3`). If the exact
    // hit missed, try matching by prefix before falling back to the task
    // filter — caller-specified names should win over "smallest by task".
    if (model === undefined && opts.namePreference !== undefined) {
      const all = await catalog.getModels();
      const prefixed = all.find((m) => m.info.deviceType === "CPU" && m.info.name.startsWith(namePref));
      if (prefixed !== undefined) {
        model = prefixed;
      }
    }

    // Preference 2: smallest model matching the task filter.
    if (model === undefined) {
      const task = opts.task ?? "chat-completion";
      const all = await catalog.getModels();
      const matching = all.filter((m) => {
        const info = m.info;
        return info.task === task && info.deviceType === "CPU";
      });
      if (matching.length === 0) {
        throw new SkipFixture(
          `No catalog model matches task='${task}' deviceType='CPU' (and preference '${namePref}' missing)`,
        );
      }
      matching.sort(
        (a, b) => (a.info.fileSizeMb ?? Number.POSITIVE_INFINITY) - (b.info.fileSizeMb ?? Number.POSITIVE_INFINITY),
      );
      model = matching[0];
    }
    if (model === undefined) {
      throw new Error("Unreachable: model selection failed");
    }

    // CI gate: refuse to trigger a real download.
    if (!model.isCached && (isCi || opts.loadModel === false)) {
      const modelName = model.info.name;
      throw new SkipFixture(
        `Selected model '${modelName}' is not in the cache; skipping because this fixture cannot use the requested lifecycle.`,
      );
    }

    if (opts.loadModel ?? true) {
      await model.load();
    }
    return { manager, catalog, model };
  } catch (error) {
    manager.dispose();
    throw error;
  }
}

async function registerStagedModel(
  manager: FoundryLocalManager,
  task: string,
  namePreference: string,
): Promise<{ catalog: Catalog; model: IModel } | undefined> {
  if (envCache === undefined) return undefined;
  const packages = [
    { task: "chat-completion", modelId: "qwen2.5-0.5b-instruct-generic-cpu:4" },
    { task: "automatic-speech-recognition", modelId: "openai-whisper-tiny-generic-cpu:4" },
    { task: "automatic-speech-recognition", modelId: "nemotron-speech-streaming-en-0.6b-generic-cpu:3" },
    { task: "embeddings", modelId: "qwen3-embedding-0.6b-generic-cpu:1" },
    { task: "ranking", modelId: process.env.FOUNDRY_TEST_CLM_MODEL ?? "clm-v0.1-8b-mixed-generic-cpu:2" },
    { task: "decision", modelId: process.env.FOUNDRY_TEST_KEV_MODEL ?? "kev-0.8b-mixed-generic-cpu:2" },
  ].filter((entry) => entry.task === task);
  const packageInfo = packages.find((entry) => entry.modelId.startsWith(namePreference)) ?? packages[0];
  if (packageInfo === undefined) return undefined;

  let packagePath = join(envCache, "Microsoft", packageInfo.modelId.replace(":", "-"));
  if (!existsSync(packagePath) || !statSync(packagePath).isDirectory()) return undefined;

  if (!existsSync(join(packagePath, "genai_config.json"))) {
    // Match DownloadManager's root-or-immediate-child resolution for multi-variant packages.
    const variant = readdirSync(packagePath, { withFileTypes: true }).find(
      (entry) => entry.isDirectory() && existsSync(join(packagePath, entry.name, "genai_config.json")),
    );
    if (variant === undefined) {
      throw new Error(
        `Staged model '${packageInfo.modelId}' has no genai_config.json in '${packagePath}' or its variants`,
      );
    }
    packagePath = join(packagePath, variant.name);
  }

  const localCatalog = manager.getCatalog(CatalogType.Local);
  try {
    return {
      catalog: localCatalog,
      model: await localCatalog.getModelVariant(packageInfo.modelId),
    };
  } catch {
    const metadata = new MutableModelInfo().setStringProperty(ModelInfoStringProperty.Task, task);
    try {
      return {
        catalog: localCatalog,
        model: await localCatalog.registerModel(packagePath, packageInfo.modelId, metadata),
      };
    } finally {
      metadata.dispose();
    }
  }
}

export function teardownRealModelManager(fixture: RealModelManagerFixture | undefined): void {
  if (fixture === undefined) return;
  if (!fixture.manager.disposed) {
    fixture.manager.dispose();
  }
}

/**
 * Sentinel error type that tests recognise as "we couldn't run this fixture
 * for an environmental reason — skip the suite". The caller catches this
 * in a beforeAll and flips a module-level flag to gate `describe.skipIf`.
 */
export class SkipFixture extends Error {
  override name = "SkipFixture";
}
