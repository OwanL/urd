using Microsoft.Data.Sqlite;
using Urd.Core.Usage;
using Urd.Core.Context;
using Urd.Core.MarkdownRendering;
using Urd.Core.Preferences;
using Urd.Core.Providers;
using Urd.Core.Security;

namespace Urd.Core.Storage;

// Opens the shared database and exposes its focused storage operations.
public sealed partial class UrdStore : IDisposable {
  private readonly Database database;
  private readonly TranscriptProjectionStorage transcriptSources;
  private readonly SessionImageCleanup sessionImages;
  private readonly SessionClosureStorage sessionClosure;
  private readonly InstructionResourceCatalog instructionCatalog;
  private int disposed;

  private UrdStore(SqliteConnection connection, string databasePath, IProfileSecretProtector protector,
      Action<ToolImageReference>? beforeUserImageRead) {
    DatabasePath = databasePath;
    database = new(connection);
    instructionCatalog = new(InstructionResourceCatalogIndex.GetPath(databasePath), new FdResourceScanner());
    InstructionDiscovery = new(instructionCatalog, InstructionResourceDiscovery.PackagedDirectory);
    string toolImagesPath = databasePath + ".tool-images";
    string markdownImagesPath = databasePath + ".markdown-images";
    string userImagesPath = databasePath + ".user-images";
    sessionImages = new(database, toolImagesPath, markdownImagesPath, userImagesPath);
    UserImages = new(database, userImagesPath, beforeUserImageRead);
    sessionClosure = new(database, sessionImages);
    var toolResults = new ToolResultCodec(new ToolImageStore(toolImagesPath));
    Sessions = new(database, PublishChildSummaryChange);
    WorkspaceTabs = new(database);
    StartingContexts = new(database);
    Prepass = new(database);
    Compactions = new(database, toolResults, UserImages);
    UserMessages = new(database, Sessions);
    Providers = new(database, protector);
    PromptQueue = new(database, UserMessages, protector, Providers);
    Continuations = new(database, toolResults, Compactions);
    MessageEdits = new(database, UserMessages, PublishHistoryRetraction);
    LlmResponses = new(database, PublishHistoryRetraction);
    MarkdownImageFiles = new(database, markdownImagesPath, PublishMarkdownImageStored);
    MarkdownImageImports = new(MarkdownImageFiles);
    AuxiliaryConversations = new(database, toolResults);
    Pauses = new(database);
    SessionInputs = new(UserMessages, PromptQueue, Continuations, Pauses);
    SessionExecutions = new(database, toolResults, AuxiliaryConversations, UserMessages, LlmResponses, UserImages, PublishHistoryRetraction);
    Tools = new(database, toolResults);
    Content = new(database);
    Subagents = new(database);
    PrepassDetails = new(database);
    Snapshots = new(database, Content, PrepassDetails);
    History = new(database, PrepassDetails);
    Positions = new(database, History);
    transcriptSources = new(database, History, Positions, Content);
    NotSentInputs = new(database);
    ProfileSecrets = new(database);
    BrowserLogins = new(database, protector);
    BrowserSites = new(database, protector);
    McpServers = new(database);
    ModelSettings = new(database);
    Preferences = new(database);
    Usage = new(database);
  }

  internal InstructionResourceDiscovery InstructionDiscovery { get; }
  internal UsageStorage Usage { get; }
  internal ProviderStorage Providers { get; }
  public ProfileSecretStorage ProfileSecrets { get; }
  internal BrowserLoginStorage BrowserLogins { get; }
  internal BrowserSiteStorage BrowserSites { get; }
  public McpServerStorage McpServers { get; }
  internal ModelSettingsStorage ModelSettings { get; }
  internal PreferencesStorage Preferences { get; }
  internal SessionStorage Sessions { get; }
  public WorkspaceTabStorage WorkspaceTabs { get; }
  internal StartingContextStorage StartingContexts { get; }
  internal PrepassStorage Prepass { get; }
  internal CompactionStorage Compactions { get; }
  internal UserImageStorage UserImages { get; }
  internal SessionInputStorage SessionInputs { get; }
  internal UserMessageStorage UserMessages { get; }
  internal PromptQueueStorage PromptQueue { get; }
  internal ContinuationStorage Continuations { get; }
  internal MessageEditStorage MessageEdits { get; }
  internal ExecutionPauseStorage Pauses { get; }
  internal SessionExecutionStorage SessionExecutions { get; }
  internal LlmResponseStorage LlmResponses { get; }
  internal MarkdownImageStorage MarkdownImageFiles { get; }
  internal MarkdownImageImports MarkdownImageImports { get; }
  internal AuxiliaryConversationStorage AuxiliaryConversations { get; }
  internal ToolStorage Tools { get; }
  internal SnapshotReader Snapshots { get; }
  internal MessageContentReader Content { get; }
  internal TranscriptHistoryReader History { get; }
  internal PrepassDetailsReader PrepassDetails { get; }
  internal TranscriptPositionReader Positions { get; }
  internal NotSentInputReader NotSentInputs { get; }
  internal SubagentContextReader Subagents { get; }

  // Raised after the durable write, without reading or formatting a transcript.
  internal event Action<Guid>? HistoryRetracted;
  internal event Action<Guid>? ChildSummaryChanged;
  internal event Action<Guid>? MarkdownImageStored;

  internal string DatabasePath { get; }
  internal TranscriptProjectionStorage TranscriptSources {
    get {
      ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
      return transcriptSources;
    }
  }

  private void PublishHistoryRetraction(Guid sessionId) => HistoryRetracted?.Invoke(sessionId);

  internal void PublishChildSummaryChange(Guid parentSessionId) => ChildSummaryChanged?.Invoke(parentSessionId);

  private void PublishMarkdownImageStored(Guid sessionId) => MarkdownImageStored?.Invoke(sessionId);

  public static UrdStore Open(string databasePath) => Open(databasePath, UnavailableProfileSecretProtector.Instance);

  public static UrdStore Open(string databasePath, IProfileSecretProtector protector) => Open(databasePath, protector, null);

  internal static UrdStore Open(string databasePath, Action<ToolImageReference>? beforeUserImageRead) =>
      Open(databasePath, UnavailableProfileSecretProtector.Instance, beforeUserImageRead);

  private static UrdStore Open(string databasePath, IProfileSecretProtector protector,
      Action<ToolImageReference>? beforeUserImageRead) {
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
    ArgumentNullException.ThrowIfNull(protector);
    databasePath = Path.GetFullPath(databasePath);
    var connection = new SqliteConnection(new SqliteConnectionStringBuilder {
      DataSource = databasePath,
      Mode = SqliteOpenMode.ReadWriteCreate,
      Pooling = false
    }.ToString());

    try {
      connection.Open();
      DatabaseSchema.Initialize(connection);
      return new UrdStore(connection, databasePath, protector, beforeUserImageRead);
    } catch {
      connection.Dispose();
      throw;
    }
  }

  // Captures the database only; external image and instruction files are not included.
  public void BackupTo(string destinationPath) {
    ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
    destinationPath = Path.GetFullPath(destinationPath);
    if (string.Equals(destinationPath, DatabasePath, OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
      throw new ArgumentException("The backup destination must differ from the database path.", nameof(destinationPath));
    database.BackupTo(destinationPath);
  }

  // The host must hold exclusive data-directory ownership and have no live sessions.
  // Recovery records uncertainty; it never sends a request or invokes a tool.
  public void RecoverInterruptedExecutions() {
    Usage.RecoverInterrupted();
    SessionExecutions.RecoverInterruptedExecutions();
    sessionImages.RemoveUnreferencedFiles();
  }

  // The manager must have fenced new work and verified cleanup of the owned execution tree.
  internal bool DeletePrimarySession(Guid sessionId, CancellationToken cancellationToken = default) =>
      DeletePrimarySessionTree(sessionId, drainedRun: null, cancellationToken) is not null;

  internal IReadOnlyList<Guid>? DeletePrimarySessionTree(Guid sessionId, Guid? drainedRun, CancellationToken cancellationToken) {
    var deleted = sessionClosure.DeletePrimary(sessionId, drainedRun, cancellationToken);
    if (deleted is not null) {
      foreach (Guid id in deleted)
        PublishHistoryRetraction(id);
    }
    return deleted;
  }

  internal (string Day, long Count) ReadClosedToday() => database.Read(transaction =>
      database.QuerySingleOrDefault(transaction, """
          SELECT date('now', 'localtime') AS day,
              COALESCE((SELECT count FROM closed_session_daily_counts WHERE day = date('now', 'localtime')), 0) AS count;
          """, row => (row.String("day"), row.Long("count"))));

  public bool IsSetupComplete() => database.Read(transaction =>
      database.Scalar<long>(transaction, "SELECT EXISTS(SELECT 1 FROM setup_completion WHERE singleton = 1);") != 0);

  public SetupStatus ReadSetupStatus() => CheckSetup(complete: false, Directory.Exists);

  // An incomplete result leaves setup untouched; completion remains valid once recorded.
  public SetupStatus CompleteSetup() => CheckSetup(complete: true, Directory.Exists);

  internal SetupStatus CheckSetup(bool complete, Func<string, bool> directoryExists) {
    SetupStatus? status;
    do {
      string? directory = Preferences.WithCurrent(preferences => preferences.WorkingDirectory);
      bool hasDirectory = !string.IsNullOrWhiteSpace(directory) && Path.IsPathFullyQualified(directory)
          && directoryExists(directory);
      status = Preferences.WithCurrent<SetupStatus?>(preferences => {
        // Use the current model choices, but only with a probe of their snapshot's directory.
        if (!string.Equals(preferences.WorkingDirectory, directory, StringComparison.Ordinal))
          return null;
        Func<SqliteTransaction, SetupStatus> check = transaction => CheckSetup(transaction, preferences, hasDirectory, complete);
        return complete ? database.Write(check) : database.Read(check);
      });
    } while (status is null);
    return status;
  }

  private SetupStatus CheckSetup(SqliteTransaction transaction, UserPreferences preferences, bool hasDirectory, bool complete) {
    bool completed = database.Scalar<long>(transaction,
        "SELECT EXISTS(SELECT 1 FROM setup_completion WHERE singleton = 1);") != 0;
    AuxiliaryModelPreferences models = preferences.ModelChoices;
    DateTimeOffset now = DateTimeOffset.UtcNow;
    var available = Providers.ListWithCatalog(transaction)
        .Where(state => state.Catalog is { Models.Count: > 0 }
            && ProviderManager.CanUsePersistedState(state, now))
        .Select(state => (state.Connection.Id, Models: state.Catalog!.Models.Where(model => model.CanSelect(state.Connection))
            .Select(model => model.Id).ToHashSet(StringComparer.Ordinal)))
        .Where(entry => entry.Models.Count > 0)
        .ToDictionary(entry => entry.Id, entry => entry.Models);
    bool hasProvider = available.Count > 0;
    bool HasAssignment(IReadOnlyList<ConfiguredModel> assignments) => assignments.Any(model =>
        available.TryGetValue(model.ConnectionId, out var ids) && ids.Contains(model.ModelId));
    bool hasBuckets = HasAssignment(models.Small) && HasAssignment(models.Medium) && HasAssignment(models.Large);
    if (complete && !completed && hasProvider && hasBuckets && hasDirectory) {
      database.Execute(transaction, "INSERT INTO setup_completion (singleton) VALUES (1) ON CONFLICT DO NOTHING;");
      completed = true;
    }
    return new(completed, hasProvider, hasBuckets, hasDirectory);
  }

  public UsageSummary ReadUsage(Guid? sessionId = null, DateTimeOffset? from = null,
      DateTimeOffset? to = null, bool detail = true) => Usage.Read(sessionId, from, to, detail);

  public PromptCacheSummary ReadPromptCache(Guid sessionId) => Usage.ReadPromptCache(sessionId);

  // Use only the saved choice, never the drive-root fallback shown in the folder picker.
  public void WarmInstructionResources() {
    if (Preferences.Read().WorkingDirectory is { } directory)
      instructionCatalog.Warm(directory);
  }

  public void Dispose() {
    if (Interlocked.Exchange(ref disposed, 1) != 0)
      return;
    instructionCatalog.DisposeAsync().AsTask().GetAwaiter().GetResult();
    MarkdownImageImports.Dispose();
    database.Dispose();
  }
}
