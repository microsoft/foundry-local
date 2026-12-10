import { join } from "node:path";

import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

const mocks = vi.hoisted(() => ({
  existsSync: vi.fn(),
  readdirSync: vi.fn(),
  statSync: vi.fn(),
  createManager: vi.fn(),
  metadata: { setStringProperty: vi.fn(), dispose: vi.fn() },
}));

vi.mock("node:fs", () => ({
  existsSync: mocks.existsSync,
  readdirSync: mocks.readdirSync,
  statSync: mocks.statSync,
}));
vi.mock("../src/foundryLocalManager.js", () => ({
  FoundryLocalManager: { create: mocks.createManager },
}));
vi.mock("../src/modelInfo.js", () => ({
  ModelInfoStringProperty: { Task: "task" },
  MutableModelInfo: class {
    setStringProperty = mocks.metadata.setStringProperty;
    dispose = mocks.metadata.dispose;
  },
}));

describe("real-model manager fixture", () => {
  const publicCatalog = { getModel: vi.fn(), getModels: vi.fn() };
  const localCatalog = { getModelVariant: vi.fn(), registerModel: vi.fn() };
  const manager = { catalog: publicCatalog, getCatalog: vi.fn(), disposed: false, dispose: vi.fn() };
  const stagedModel = { isCached: true, load: vi.fn() };
  const publicModel = {
    get info() {
      if (manager.disposed) throw new Error("Manager has been disposed");
      return { name: "public-model", deviceType: "CPU", task: "chat-completion" };
    },
    isCached: false,
    load: vi.fn(),
  };

  beforeEach(() => {
    vi.resetModules();
    vi.resetAllMocks();
    vi.stubEnv("FOUNDRY_TEST_DATA_DIR", "/model-cache");
    vi.stubEnv("CI", "true");
    vi.stubEnv("TF_BUILD", undefined);
    vi.stubEnv("FOUNDRY_TEST_CLM_MODEL", undefined);
    vi.stubEnv("FOUNDRY_TEST_KEV_MODEL", undefined);
    mocks.existsSync.mockReturnValue(true);
    mocks.statSync.mockReturnValue({ isDirectory: () => true });
    mocks.createManager.mockReturnValue(manager);
    mocks.metadata.setStringProperty.mockReturnValue(mocks.metadata);
    manager.disposed = false;
    manager.dispose.mockImplementation(() => {
      manager.disposed = true;
    });
    manager.getCatalog.mockReturnValue(localCatalog);
    publicCatalog.getModel.mockResolvedValue(publicModel);
    publicCatalog.getModels.mockResolvedValue([publicModel]);
    publicModel.isCached = false;
    localCatalog.getModelVariant.mockRejectedValue(new Error("Not registered"));
    localCatalog.registerModel.mockResolvedValue(stagedModel);
  });

  afterEach(() => {
    vi.unstubAllEnvs();
  });

  it.each([
    ["chat-completion", "qwen2.5-0.5b-instruct-generic-cpu:4", "qwen2.5-0.5b-instruct-generic-cpu:4"],
    ["automatic-speech-recognition", "openai-whisper-tiny-generic-cpu", "openai-whisper-tiny-generic-cpu:4"],
    [
      "automatic-speech-recognition",
      "nemotron-speech-streaming-en-0.6b-generic-cpu",
      "nemotron-speech-streaming-en-0.6b-generic-cpu:3",
    ],
    ["embeddings", "qwen3-embedding-0.6b-generic-cpu", "qwen3-embedding-0.6b-generic-cpu:1"],
    ["ranking", "clm", "clm-v0.1-8b-mixed-generic-cpu:2"],
    ["decision", "kev", "kev-0.8b-mixed-generic-cpu:2"],
  ])("uses the staged %s package instead of an uncached public model", async (task, namePreference, modelId) => {
    if (task === "ranking" || task === "decision") {
      mocks.existsSync.mockImplementation(
        (path: string) => !path.endsWith("genai_config.json") || path.endsWith(join("v2", "genai_config.json")),
      );
      mocks.readdirSync.mockReturnValue([{ name: "v2", isDirectory: () => true }]);
    }
    const { setupRealModelManager } = await import("./_fixtures/realModelManager.js");
    const fixture = await setupRealModelManager({ task, namePreference, loadModel: false });

    expect(fixture.model).toBe(stagedModel);
    expect(fixture.catalog).toBe(localCatalog);
    const expectedPath =
      task === "ranking" || task === "decision"
        ? expect.stringMatching(new RegExp(`${modelId.replace(":", "-")}[/\\\\]v2$`))
        : expect.stringContaining(modelId.replace(":", "-"));
    expect(localCatalog.registerModel).toHaveBeenCalledWith(expectedPath, modelId, mocks.metadata);
    expect(mocks.metadata.setStringProperty).toHaveBeenCalledWith("task", task);
    expect(mocks.metadata.dispose).toHaveBeenCalledOnce();
    expect(publicCatalog.getModel).not.toHaveBeenCalled();
    expect(publicCatalog.getModels).not.toHaveBeenCalled();
    expect(stagedModel.load).not.toHaveBeenCalled();
    expect(manager.dispose).not.toHaveBeenCalled();
  });

  it("loads the default staged chat model without a public catalog request", async () => {
    publicCatalog.getModels.mockRejectedValue(new Error("Catalog HTTP 400"));
    publicCatalog.getModel.mockRejectedValue(new Error("Catalog HTTP 400"));
    const { setupRealModelManager } = await import("./_fixtures/realModelManager.js");
    const fixture = await setupRealModelManager();

    expect(fixture.model).toBe(stagedModel);
    expect(stagedModel.load).toHaveBeenCalledOnce();
    expect(publicCatalog.getModel).not.toHaveBeenCalled();
    expect(publicCatalog.getModels).not.toHaveBeenCalled();
  });

  it("reuses a registered staged package without registering it again", async () => {
    localCatalog.getModelVariant.mockResolvedValue(stagedModel);
    const { setupRealModelManager } = await import("./_fixtures/realModelManager.js");
    const fixture = await setupRealModelManager({ task: "ranking", namePreference: "clm", loadModel: false });

    expect(fixture.model).toBe(stagedModel);
    expect(localCatalog.registerModel).not.toHaveBeenCalled();
    expect(publicCatalog.getModel).not.toHaveBeenCalled();
  });

  it("uses the explicitly provisioned public CPU package for ranking", async () => {
    const modelId = "clm-v0.1-8b-generic-cpu:2";
    vi.stubEnv("FOUNDRY_TEST_CLM_MODEL", modelId);
    mocks.existsSync.mockImplementation(
      (path: string) => !path.endsWith("genai_config.json") || path.endsWith(join("v2", "genai_config.json")),
    );
    mocks.readdirSync.mockReturnValue([{ name: "v2", isDirectory: () => true }]);
    const { setupRealModelManager } = await import("./_fixtures/realModelManager.js");
    await setupRealModelManager({ task: "ranking", namePreference: "clm", loadModel: false });

    expect(localCatalog.registerModel).toHaveBeenCalledWith(
      join("/model-cache", "Microsoft", "clm-v0.1-8b-generic-cpu-2", "v2"),
      modelId,
      mocks.metadata,
    );
  });

  it("registers the runtime directory inside a multi-variant staged package", async () => {
    mocks.existsSync.mockImplementation(
      (path: string) => !path.endsWith("genai_config.json") || path.endsWith(join("cpu-int4", "genai_config.json")),
    );
    mocks.readdirSync.mockReturnValue([
      { name: "README.md", isDirectory: () => false },
      { name: "cpu-int4", isDirectory: () => true },
    ]);
    const { setupRealModelManager } = await import("./_fixtures/realModelManager.js");
    await setupRealModelManager({ loadModel: false });

    expect(localCatalog.registerModel).toHaveBeenCalledWith(
      expect.stringMatching(/qwen2\.5-0\.5b-instruct-generic-cpu-4[/\\]cpu-int4$/),
      "qwen2.5-0.5b-instruct-generic-cpu:4",
      mocks.metadata,
    );
  });

  it("rejects a staged package without a runtime config and releases the manager", async () => {
    mocks.existsSync.mockImplementation((path: string) => !path.endsWith("genai_config.json"));
    mocks.readdirSync.mockReturnValue([]);
    const { setupRealModelManager } = await import("./_fixtures/realModelManager.js");

    await expect(setupRealModelManager()).rejects.toThrow("has no genai_config.json");
    expect(localCatalog.registerModel).not.toHaveBeenCalled();
    expect(manager.dispose).toHaveBeenCalledOnce();
  });

  it.each(["registration", "load"])("releases the manager after a %s failure", async (stage) => {
    const error = new Error(`${stage} failed`);
    if (stage === "registration") localCatalog.registerModel.mockRejectedValue(error);
    else stagedModel.load.mockRejectedValue(error);
    const { setupRealModelManager } = await import("./_fixtures/realModelManager.js");

    await expect(setupRealModelManager()).rejects.toBe(error);
    expect(manager.dispose).toHaveBeenCalledOnce();
    expect(mocks.metadata.dispose).toHaveBeenCalledOnce();
  });

  it("keeps the public-model fallback when no staged package exists", async () => {
    mocks.existsSync.mockImplementation((path: string) => path === "/model-cache");
    publicModel.isCached = true;
    const { setupRealModelManager } = await import("./_fixtures/realModelManager.js");
    const fixture = await setupRealModelManager({ task: "ranking", namePreference: "clm", loadModel: false });

    expect(fixture.model).toBe(publicModel);
    expect(fixture.catalog).toBe(publicCatalog);
    expect(localCatalog.registerModel).not.toHaveBeenCalled();
  });

  it.each([
    { ci: "true", loadModel: true },
    { ci: undefined, loadModel: false },
  ])("skips an uncached model before disposing its diagnostic data (%j)", async ({ ci, loadModel }) => {
    vi.stubEnv("CI", ci);
    mocks.existsSync.mockImplementation((path: string) => path === "/model-cache");
    const { setupRealModelManager, SkipFixture } = await import("./_fixtures/realModelManager.js");
    const setup = setupRealModelManager({ loadModel });

    await expect(setup).rejects.toBeInstanceOf(SkipFixture);
    await expect(setup).rejects.toThrow("Selected model 'public-model' is not in the cache");
    expect(manager.dispose).toHaveBeenCalledOnce();
    expect(publicModel.load).not.toHaveBeenCalled();
  });
});
