import type { ModelSettings } from "../ModelSettings.ts";
import type { ProviderConnection } from "../ProviderConnection.ts";
import { usesDeviceSignIn, type ProviderSignIn } from "../ProviderSignIn.ts";
import {
  canOfferBuckets,
  offerBucketsAfterRefresh,
  saveBucketSuggestions,
} from "./models/ProviderBucketSetup.ts";
import { connectionCommands } from "./connections/ProviderConnectionCommands.ts";
import { forgetConnectionStatus } from "./connections/ProviderConnectionRecords.ts";
import { providerReady, signInPending } from "../ProviderConnectionStatus.ts";
import { credentialCommands } from "./connections/ProviderCredentialCommands.ts";
import { modelCommands, type ModelSettingsEdit } from "./models/ProviderModelCommands.ts";
import { commandFailureNotice, type RunProviderCommand } from "./ProviderSettingsCommand.ts";
import { readProviderSettings } from "./ProviderSettingsReadCycle.ts";
import { providerSignInTabs } from "./connections/ProviderSignInTabs.ts";
import type {
  AddDraft,
  Confirmation,
  ConnectionBindingDraft,
  ConnectionDraft,
  ProviderChoice,
  ProviderSettingsClient,
  ProviderSettingsSnapshot,
} from "./ProviderSettingsTypes.ts";

const customDefaults: ConnectionBindingDraft = {
  endpoint: "",
  api: "openAIResponses",
  authentication: "apiKey",
};

const ollamaDefaults: ConnectionBindingDraft = {
  endpoint: "http://127.0.0.1:11434/v1",
  api: "openAIChatCompletions",
  authentication: "none",
};

interface SetupContext {
  readonly connection: ProviderConnection;
  readonly view: number;
}

interface BucketSetupRequest extends SetupContext {
  readonly abort: AbortController;
}

// Kept alive by the always-mounted hook. Commands never receive an AbortSignal.
export class ProviderSettingsController {
  private currentSnapshot: ProviderSettingsSnapshot = {
    connections: [],
    selectedId: null,
    loaded: false,
    reading: false,
    pending: null,
    notice: null,
    uncertain: false,
    connectionsReloadedAfterUncertainty: false,
    errors: {},
    credentials: {},
    catalogs: {},
    modelSettings: {},
    modelDrafts: {},
    signIns: {},
    blockedSignIns: {},
    drafts: {},
    reviewedConnections: {},
    add: { choice: "chatGpt", ...customDefaults },
    apiKey: "",
    confirmation: null,
    bucketSetup: null,
  };

  private readonly addDrafts = new Map<ProviderChoice, AddDraft>();
  private setupVisible = false;
  private setupView = 0;
  private newConnectionId: string | null = null;
  private bucketRequest: BucketSetupRequest | null = null;
  private uncertainModelConnectionId: string | null = null;
  private disposed = false;
  private active = false;
  private visible = false;
  private readAbort: AbortController | null = null;
  private refreshQueued = false;
  private timer: ReturnType<typeof setTimeout> | undefined;
  private readonly listeners = new Set<() => void>();
  private readonly client: ProviderSettingsClient;
  private readonly changed: () => void;
  private readonly onReady: ((connectionId: string) => Promise<boolean> | undefined) | undefined;
  private readonly refreshPreferences: (() => Promise<void>) | undefined;
  private readonly offerProviderBuckets: boolean;
  private readonly connectionCommands: ReturnType<typeof connectionCommands>;
  private readonly credentialCommands: ReturnType<typeof credentialCommands>;
  private readonly modelCommands: ReturnType<typeof modelCommands>;
  private readonly signInTabs: ReturnType<typeof providerSignInTabs>;
  private readonly unsubscribeDiscovery: () => void;

  constructor(
    client: ProviderSettingsClient,
    changed: () => void,
    onReady?: (connectionId: string) => Promise<boolean> | undefined,
    refreshPreferences?: () => Promise<void>,
    offerProviderBuckets = true,
  ) {
    this.client = client;
    this.changed = changed;
    this.onReady = onReady;
    this.refreshPreferences = refreshPreferences;
    this.offerProviderBuckets = offerProviderBuckets;
    const snapshot = () => this.snapshot;
    const publish = (update: Partial<ProviderSettingsSnapshot>) => this.patch(update);
    this.connectionCommands = connectionCommands(
      client,
      this.command,
      snapshot,
      publish,
      (connection, kind) => this.forgetStatus(connection, kind),
    );
    this.credentialCommands = credentialCommands(client, this.command, snapshot, publish);
    this.modelCommands = modelCommands(client, this.command, snapshot, publish);
    this.unsubscribeDiscovery = client.catalogDiscovery.subscribe((id, state, catalog) => {
      if (!this.snapshot.connections.some((connection) => connection.id === id)) return;
      if (catalog) {
        this.patch({ catalogs: { ...this.snapshot.catalogs, [id]: catalog } });
      } else {
        for (const listener of this.listeners) listener();
        if (state?.phase === "uncertain" || state?.phase === "alreadyRunning") void this.read();
      }
    });
    this.signInTabs = providerSignInTabs({
      snapshot,
      publish,
      activity: () => ({
        canMutate: this.canMutate,
        visible: this.visible,
        setupVisible: this.setupVisible,
        setupView: this.setupView,
        disposed: this.disposed,
      }),
      createConnection: (created) => this.createConnection(created),
      commands: this.credentialCommands,
      notifyProviderReady: (connection, view) => this.notifyProviderReady({ connection, view }),
      changed,
    });
  }

  get snapshot(): ProviderSettingsSnapshot {
    return this.currentSnapshot;
  }

  subscribe(listener: () => void): () => void {
    this.listeners.add(listener);
    return () => this.listeners.delete(listener);
  }

  setActivity(active: boolean, visible: boolean, providersTab = active): void {
    const wasReadable = this.canRead;
    const wasSetupVisible = this.setupVisible;
    if (this.visible && !visible) this.signInTabs.onHidden();
    this.active = active;
    this.visible = visible;
    this.setupVisible = active && providersTab;
    if (wasSetupVisible && !this.setupVisible) this.leaveSetupView();
    if (!active) this.patch({ apiKey: "", confirmation: null });
    if (!this.canRead) this.stopReads();
    if (this.canRead && !wasReadable) void this.read();
  }

  private get canRead(): boolean {
    return !this.disposed && this.active && this.visible && this.snapshot.pending === null;
  }

  dispose(): void {
    this.disposed = true;
    this.unsubscribeDiscovery();
    this.stopReads();
    this.signInTabs.dispose();
    this.clearBucketRequest();
  }

  private get canMutate(): boolean {
    return (
      !this.disposed && this.active && this.snapshot.pending === null && !this.snapshot.uncertain
    );
  }

  private patch(update: Partial<ProviderSettingsSnapshot>): void {
    const previousSignIns = this.currentSnapshot.signIns;
    this.currentSnapshot = { ...this.currentSnapshot, ...update };
    if (update.signIns) {
      for (const connection of this.currentSnapshot.connections) {
        const id = connection.id;
        const signIn = update.signIns[id];
        if (!signIn || signIn === previousSignIns[id]) continue;
        if (usesDeviceSignIn(connection.route))
          this.client.catalogDiscovery.observeServerRefreshedSignIn(signIn);
        if (connection.route === "chatGpt" && signIn.status === "completed")
          this.client.catalogDiscovery.invalidate(id);
      }
    }
    if (this.bucketRequest && !this.isCurrentSetup(this.bucketRequest)) {
      this.clearBucketRequest();
      this.currentSnapshot = { ...this.currentSnapshot, bucketSetup: null };
    }
    for (const listener of this.listeners) listener();
  }

  select(id: string | null): void {
    this.leaveSetupView();
    this.patch({ selectedId: id, apiKey: "", confirmation: null });
    if (this.canRead) {
      this.stopReads();
      void this.read();
    }
  }

  private leaveSetupView(): void {
    this.setupView++;
    this.newConnectionId = null;
    this.skipBucketSuggestions();
  }

  private isCurrentSetup({ connection, view }: SetupContext): boolean {
    if (!this.setupVisible || view !== this.setupView || this.snapshot.selectedId !== connection.id)
      return false;
    const saved = this.snapshot.connections.find(({ id }) => id === connection.id);
    return canOfferBuckets(connection, saved, this.snapshot.credentials[connection.id]);
  }

  private clearBucketRequest(): void {
    this.bucketRequest?.abort.abort();
    this.bucketRequest = null;
  }

  skipBucketSuggestions(): void {
    this.clearBucketRequest();
    if (this.snapshot.bucketSetup) this.patch({ bucketSetup: null });
  }

  private notifyProviderReady(context: SetupContext, newlyCreated = false): boolean {
    const offer = newlyCreated || this.newConnectionId === context.connection.id;
    if (offer) this.newConnectionId = null;
    const ready = this.onReady?.(context.connection.id);
    if (!ready) return false;
    if (offer && this.offerProviderBuckets) void this.startBucketSuggestions(context, ready);
    else void ready.catch(() => {});
    return true;
  }

  private async startBucketSuggestions(
    context: SetupContext,
    ready: Promise<boolean>,
  ): Promise<void> {
    const request = { ...context, abort: new AbortController() };
    if (this.isCurrentSetup(context)) {
      this.clearBucketRequest();
      this.bucketRequest = request;
      this.patch({ bucketSetup: { phase: "loading" } });
    }
    await offerBucketsAfterRefresh(
      context.connection,
      ready,
      () => this.client.getBucketSuggestions(context.connection.id, request.abort.signal),
      () => this.bucketRequest === request,
      (setup) => (setup ? this.patch({ bucketSetup: setup }) : this.skipBucketSuggestions()),
    );
  }

  async confirmBucketSuggestions(): Promise<void> {
    const request = this.bucketRequest;
    const setup = this.snapshot.bucketSetup;
    if (!request || setup?.phase !== "offered" || !this.canMutate || this.snapshot.confirmation)
      return;
    this.patch({ bucketSetup: { phase: "saving", proposal: setup.proposal } });
    await saveBucketSuggestions(
      () => this.client.confirmBucketSuggestions(setup.proposal),
      () => this.refreshPreferences?.(),
      (setup) => {
        if (this.bucketRequest === request) this.patch({ bucketSetup: setup });
      },
    );
  }

  chooseProvider(choice: ProviderChoice): void {
    const current = this.snapshot.add;
    if (choice === current.choice) return;
    if (current.choice === "custom" || current.choice === "ollama")
      this.addDrafts.set(current.choice, current);
    const defaults = choice === "ollama" ? ollamaDefaults : customDefaults;
    this.patch({ add: this.addDrafts.get(choice) ?? { choice, ...defaults } });
  }

  editAdd(update: Partial<ConnectionBindingDraft>): void {
    this.patch({ add: { ...this.snapshot.add, ...update } });
  }

  edit(id: string, update: Partial<ConnectionDraft>): void {
    const draft = this.snapshot.drafts[id];
    if (!draft || this.snapshot.confirmation) return;
    this.signInTabs.onConnectionEdited(id);
    if (this.newConnectionId === id) this.newConnectionId = null;
    this.patch({ drafts: { ...this.snapshot.drafts, [id]: { ...draft, ...update } } });
  }

  editModel(settings: ModelSettings, update: ModelSettingsEdit): void {
    if (this.canMutate) this.modelCommands.edit(settings, update);
  }

  reviewConnection(id: string): void {
    if (!this.canMutate || this.snapshot.confirmation) return;
    const connection = this.snapshot.connections.find((item) => item.id === id);
    if (!connection) return;
    const notice = this.snapshot.notice;
    this.patch({
      reviewedConnections: { ...this.snapshot.reviewedConnections, [id]: connection },
      ...(notice?.outcome === "conflict" && notice.connectionId === id ? { notice: null } : {}),
    });
  }

  setApiKey(apiKey: string): void {
    this.patch({ apiKey });
  }

  dismissConfirmation(): void {
    this.patch({ confirmation: null });
  }

  allowNewCommands(): void {
    if (this.snapshot.uncertain && this.snapshot.connectionsReloadedAfterUncertainty) {
      this.uncertainModelConnectionId = null;
      this.patch({ uncertain: false, connectionsReloadedAfterUncertainty: false, notice: null });
    }
  }

  private stopReads(): void {
    clearTimeout(this.timer);
    this.timer = undefined;
    this.readAbort?.abort();
    this.readAbort = null;
    if (this.snapshot.reading) this.patch({ reading: false });
  }

  async read(): Promise<void> {
    if (!this.canRead || this.readAbort) return;
    this.refreshQueued = false;
    this.stopReads();
    const abort = new AbortController();
    this.readAbort = abort;
    this.patch({ reading: true });
    const isCurrent = () => this.readAbort === abort && !abort.signal.aborted;
    try {
      await readProviderSettings(this.client, {
        signal: abort.signal,
        isCurrent,
        snapshot: () => this.snapshot,
        publish: (update) => this.patch(update),
        uncertainModelConnectionId: () => this.uncertainModelConnectionId,
        forgetSetupSignIn: this.signInTabs.forgetSetupSignIn,
        captureSignInCompletion: this.signInTabs.captureSignInCompletion,
      });
    } finally {
      if (isCurrent()) {
        this.readAbort = null;
        this.patch({ reading: false });
        this.schedulePoll();
      }
    }
  }

  async refresh(): Promise<void> {
    if (this.disposed || !this.active || !this.visible) return;
    if (this.snapshot.pending !== null) {
      this.refreshQueued = true;
      return;
    }
    this.refreshQueued = false;
    this.stopReads();
    await this.read();
  }

  refreshAfterSecrets(): void {
    this.stopReads();
    this.changed();
    if (this.canRead) void this.read();
  }

  private schedulePoll(): void {
    clearTimeout(this.timer);
    this.timer = undefined;
    if (!this.canRead || this.readAbort) return;
    const pending = Object.values(this.snapshot.signIns).some(signInPending);
    const delay = pending && Object.keys(this.snapshot.errors).length === 0 ? 2000 : 10000;
    this.timer = setTimeout(() => {
      this.timer = undefined;
      void this.read();
    }, delay);
  }

  private readonly command: RunProviderCommand = async (operation, run, apply, options) => {
    if (!this.canMutate) return;
    this.stopReads();
    this.patch({ pending: operation, notice: null, apiKey: "", confirmation: null });
    let changed = false;
    let afterSuccess: (() => boolean) | undefined;
    try {
      const result = await run();
      const disconnect = apply(result);
      this.patch({
        notice: {
          operation,
          outcome: "succeeded",
          disconnect: operation === "disconnect" ? (disconnect ?? null) : null,
        },
      });
      changed = true;
      afterSuccess = () => options?.afterSuccess?.(result) ?? false;
    } catch (error) {
      const notice = commandFailureNotice(operation, error, options?.connectionId);
      if (notice.outcome === "rejected") this.patch({ notice });
      else if (notice.outcome === "conflict") {
        this.patch({ notice });
        changed = true;
      } else {
        this.uncertainModelConnectionId = options?.modelConnectionId ?? null;
        this.patch({ notice, uncertain: true, connectionsReloadedAfterUncertainty: false });
        changed = true;
      }
    } finally {
      this.patch({ pending: null });
    }
    const refreshAfterCommand = changed && !afterSuccess?.();
    if (refreshAfterCommand) this.changed();
    if (this.canRead && (refreshAfterCommand || this.refreshQueued)) await this.refresh();
    else this.schedulePoll();
  };

  create(): Promise<void> {
    return this.createConnection();
  }

  createAndSignIn(): Promise<void> {
    return this.signInTabs.createAndSignIn();
  }

  private createConnection(
    created?: (connection: ProviderConnection, view: number) => void,
  ): Promise<void> {
    const view = this.setupView;
    return this.connectionCommands.create((connection) => {
      if (connection.authentication === "none")
        return this.notifyProviderReady({ connection, view }, true);
      if (
        this.offerProviderBuckets &&
        this.setupVisible &&
        this.setupView === view &&
        this.snapshot.selectedId === connection.id
      )
        this.newConnectionId = connection.id;
      created?.(connection, view);
      return false;
    });
  }

  private credentialsUnavailable(connection: ProviderConnection): boolean {
    return (
      connection.authentication !== "none" &&
      !!this.snapshot.credentials[connection.id]?.credentialsUnavailable
    );
  }

  save(connection: ProviderConnection): Promise<void> {
    return this.canMutate && !this.credentialsUnavailable(connection)
      ? this.connectionCommands.save(connection)
      : Promise.resolve();
  }

  requestConfirmation(kind: "disconnect" | "remove", connection: ProviderConnection): void {
    if (this.canMutate && !this.credentialsUnavailable(connection))
      this.patch({ confirmation: { kind, connection } });
  }

  async confirm(): Promise<void> {
    const confirmation = this.snapshot.confirmation;
    if (!confirmation || !this.canMutate || this.credentialsUnavailable(confirmation.connection))
      return;
    if (this.bucketRequest?.connection.id === confirmation.connection.id)
      this.skipBucketSuggestions();
    await this.connectionCommands.confirm(confirmation);
  }

  private forgetStatus(connection: ProviderConnection, kind: Confirmation["kind"]): void {
    const { id } = connection;
    if (kind === "disconnect" && connection.authentication === "none")
      this.client.catalogDiscovery.suppress(id);
    else this.client.catalogDiscovery.invalidate(id);
    if (this.newConnectionId === id) this.newConnectionId = null;
    if (this.bucketRequest?.connection.id === id) this.skipBucketSuggestions();
    const signIn = this.snapshot.signIns[id];
    if (signIn) this.signInTabs.forgetSetupSignIn(signIn.id);
    this.patch(forgetConnectionStatus(this.snapshot, id));
  }

  replaceApiKey(connection: ProviderConnection, setup = false): Promise<void> {
    if (this.credentialsUnavailable(connection)) return Promise.resolve();
    const view = this.setupView;
    return this.credentialCommands.replaceApiKey(
      connection,
      () => this.client.catalogDiscovery.invalidate(connection.id),
      setup ? () => this.notifyProviderReady({ connection, view }) : undefined,
    );
  }

  beginSignIn(connection: ProviderConnection, setup = false): Promise<void> {
    if (this.credentialsUnavailable(connection)) return Promise.resolve();
    return this.signInTabs.beginSignIn(connection, setup);
  }

  cancelSignIn(signIn: ProviderSignIn): Promise<void> {
    const connection = this.snapshot.connections.find((item) => item.id === signIn.connectionId);
    if (connection && this.credentialsUnavailable(connection)) return Promise.resolve();
    if (this.newConnectionId === signIn.connectionId) this.newConnectionId = null;
    return this.signInTabs.cancelSignIn(signIn);
  }

  saveModelSettings(settings: ModelSettings): Promise<void> {
    return this.modelCommands.save(settings);
  }

  retryModels(connection: ProviderConnection): Promise<boolean> {
    const status = this.snapshot.credentials[connection.id];
    if (!this.canMutate || this.snapshot.confirmation || !providerReady(connection, status))
      return Promise.resolve(false);
    return this.client.catalogDiscovery.retry(connection.id);
  }
}
