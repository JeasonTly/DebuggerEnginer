namespace TestEngineer.Core.Models;

/// <summary>驱动字段或节点的采集状态（区分空值、未提供、权限拒绝、格式未知与传输失败）。</summary>
public enum DriverFieldStatus
{
    Available,
    Empty,
    NotProvided,
    PermissionDenied,
    UnrecognizedFormat,
    TransportFailed,
}

/// <summary>内核日志跟随模式。</summary>
public enum KernelLogFollowMode
{
    DmesgFollow,
    DevKmsg,
    SnapshotOnly,
}

/// <summary>总线类别。</summary>
public enum DriverBusKind
{
    I2c,
    Spi,
}

/// <summary>总线节点角色。</summary>
public enum DriverBusRole
{
    Client,
    Adapter,
    MuxChannel,
}

/// <summary>外设驱动绑定状态。</summary>
public enum DriverBindingState
{
    Bound,
    Unbound,
    UnknownAccessDenied,
}

/// <summary>Input 设备识别分类。</summary>
public enum InputDeviceKind
{
    Touchscreen,
    Touchpad,
    TouchCandidate,
    KeySwitch,
    Other,
}

/// <summary>tinymix CLI 语法变体。</summary>
public enum TinyMixSyntax
{
    LegacyPositional,
    Subcommand,
    Unknown,
}

/// <summary>单次设备端采集的统一包装（保留时间、命令、退出码、原文与错误）。</summary>
public sealed record DriverCaptureMeta(
    string Serial,
    string? BootId,
    DateTimeOffset CapturedAt,
    string CommandOrSource,
    int ExitCode,
    string StandardError,
    bool Truncated = false)
{
    public string TimestampText => CapturedAt.ToLocalTime().ToString("HH:mm:ss");
}

/// <summary>目标设备的系统、内核、权限与随板工具探测结果。</summary>
public sealed record DriverEnvironmentInfo(
    string Serial,
    string KernelRelease,
    int KernelMajor,
    int KernelMinor,
    int AndroidSdk,
    string BuildFingerprint,
    string BuildType,
    bool IsDebuggable,
    string Hardware,
    string BoardPlatform,
    string SocSummary,
    int Uid,
    string SeLinuxMode,
    string? BootId,
    string? DebugfsRoot,
    bool SupportsDmesgFollow,
    bool CanReadDevKmsg,
    IReadOnlyDictionary<string, string> ToolPaths,
    DateTimeOffset CapturedAt)
{
    public bool IsRoot => Uid == 0;

    public bool CanRequestAdbRoot =>
        !IsRoot && (IsDebuggable || BuildType.Equals("userdebug", StringComparison.OrdinalIgnoreCase)
                                 || BuildType.Equals("eng", StringComparison.OrdinalIgnoreCase));

    public string IdentityBadge => IsRoot ? "root (uid=0)" : $"shell (uid={Uid})";

    public string KernelBadge => string.IsNullOrWhiteSpace(KernelRelease) ? TestEngineer.Core.Localization.Loc.T("未知内核") : KernelRelease;

    public bool HasTool(string name) =>
        ToolPaths.TryGetValue(name, out var path) && !string.IsNullOrWhiteSpace(path);
}

// ================= 1. 内核日志与启动状态 =================

public sealed record InitServiceEntry(
    string Name,
    string State,
    int RestartObservedCount = 0)
{
    public bool IsRepeatedlyRestarting => RestartObservedCount >= 2;
}

public sealed record KernelBootSummary(
    DriverCaptureMeta Meta,
    double? UptimeSeconds,
    string BootCompleted,
    string DevBootComplete,
    string BootReason,
    DriverFieldStatus DeferredStatus,
    IReadOnlyList<string> DeferredDevices,
    IReadOnlyList<InitServiceEntry> AbnormalServices,
    DriverFieldStatus PstoreStatus,
    IReadOnlyList<string> PstoreEntries,
    DriverFieldStatus DmesgStatus,
    string DmesgTimeRange,
    IReadOnlyList<string> ProbeErrorLines,
    KernelLogFollowMode RecommendedFollowMode,
    string RawOutput);

// ================= 2. GPIO 状态 =================

public sealed record GpioControllerInfo(
    string Name,
    string Path,
    string Label,
    int? BaseGpio,
    int? LineCount,
    string Source);

public sealed record GpioLineEntry(
    string Key,
    string Chip,
    int Offset,
    int? GlobalGpio,
    string LineName,
    string Consumer,
    string Direction,
    bool ActiveLow,
    string DinLevel,
    string DoutLevel,
    string MuxFunction,
    string PullBias,
    string DriveStrength,
    string IrqInfo,
    IReadOnlyList<string> Sources,
    string? ConflictNote = null,
    string? DeltaNote = null)
{
    public bool IsUsed =>
        !string.IsNullOrWhiteSpace(Consumer)
        && !Consumer.Equals("unused", StringComparison.OrdinalIgnoreCase)
        && !Consumer.Equals("[unused]", StringComparison.OrdinalIgnoreCase);

    public bool HasDelta => !string.IsNullOrWhiteSpace(DeltaNote);

    public string DisplayId => GlobalGpio is { } g ? $"GPIO {g} ({Chip}+{Offset})" : $"{Chip}+{Offset}";

    public string EffectiveLevel
    {
        get
        {
            if (Direction.Equals("in", StringComparison.OrdinalIgnoreCase) && !IsMissing(DinLevel))
            {
                return DinLevel;
            }

            if (Direction.Equals("out", StringComparison.OrdinalIgnoreCase) && !IsMissing(DoutLevel))
            {
                return DoutLevel;
            }

            if (!IsMissing(DinLevel) && !IsMissing(DoutLevel) && DinLevel != DoutLevel)
            {
                return $"DIN={DinLevel} / DOUT={DoutLevel}";
            }

            if (!IsMissing(DinLevel)) return DinLevel;
            if (!IsMissing(DoutLevel)) return DoutLevel;
            return "未提供";
        }
    }

    public string SourcesSummary => Sources.Count == 0 ? "—" : string.Join(" + ", Sources);

    private static bool IsMissing(string v) =>
        string.IsNullOrWhiteSpace(v) || v == "未提供" || v == "—";
}

public sealed record GpioSnapshot(
    DriverCaptureMeta Meta,
    DriverFieldStatus Status,
    string StatusMessage,
    IReadOnlyList<GpioControllerInfo> Controllers,
    IReadOnlyList<GpioLineEntry> Lines,
    string RawOutput);

// ================= 3. I2C / SPI 总线与节点 =================

public sealed record AssociatedNodeEntry(
    string DisplayPath,
    string Subsystem,
    string? DevNodePath,
    string SysfsPath,
    bool AttributionConfirmed);

public sealed record BusDeviceEntry(
    DriverBusKind Bus,
    DriverBusRole Role,
    string DeviceId,
    string? BusNumber,
    string? AddressOrChipSelect,
    string SysfsRealPath,
    string Name,
    DriverFieldStatus NameStatus,
    string Modalias,
    DriverFieldStatus ModaliasStatus,
    IReadOnlyList<string> Compatibles,
    DriverFieldStatus CompatibleStatus,
    string DriverName,
    DriverBindingState BindingState,
    IReadOnlyList<AssociatedNodeEntry> Nodes)
{
    public string BusLabel => Bus == DriverBusKind.I2c ? "I²C" : "SPI";

    public string RoleLabel => Role switch
    {
        DriverBusRole.Adapter => TestEngineer.Core.Localization.Loc.T("控制器"),
        DriverBusRole.MuxChannel => TestEngineer.Core.Localization.Loc.T("MUX 总线"),
        _ => TestEngineer.Core.Localization.Loc.T("外设"),
    };

    public string BindingLabel => BindingState switch
    {
        DriverBindingState.Bound => DriverName,
        DriverBindingState.Unbound => TestEngineer.Core.Localization.Loc.T("未绑定"),
        _ => TestEngineer.Core.Localization.Loc.T("权限受限(未知)"),
    };

    public string NameOrCompatible
    {
        get
        {
            if (Compatibles.Count > 0)
            {
                return string.IsNullOrWhiteSpace(Name)
                    ? string.Join(", ", Compatibles)
                    : $"{Name} ({string.Join(", ", Compatibles)})";
            }

            if (!string.IsNullOrWhiteSpace(Name)) return Name;
            if (!string.IsNullOrWhiteSpace(Modalias)) return Modalias;
            return NameStatus == DriverFieldStatus.PermissionDenied ? TestEngineer.Core.Localization.Loc.T("（属性权限受限）") : "—";
        }
    }

    public string NodesSummary =>
        Nodes.Count == 0
            ? "—"
            : string.Join(", ", Nodes.Select(n => n.AttributionConfirmed ? n.DisplayPath : n.DisplayPath + TestEngineer.Core.Localization.Loc.T("(归属待核)")));
}

public sealed record BusDeviceSnapshot(
    DriverCaptureMeta Meta,
    DriverFieldStatus Status,
    string StatusMessage,
    IReadOnlyList<BusDeviceEntry> Devices,
    string RawOutput);

// ================= 4. TP / Input =================

public sealed record InputDeviceEntry(
    string EventPath,
    int EventNumber,
    string Name,
    string Phys,
    string SysfsPath,
    string Handlers,
    InputDeviceKind Kind,
    string ClassificationReason,
    IReadOnlyList<string> InputProps,
    bool HasMtSlot,
    bool HasBtnTouch,
    string? AxisXRange,
    string? AxisYRange,
    string? AccessError = null)
{
    public string KindLabel => Kind switch
    {
        InputDeviceKind.Touchscreen => TestEngineer.Core.Localization.Loc.T("TP 触摸屏"),
        InputDeviceKind.Touchpad => TestEngineer.Core.Localization.Loc.T("触摸板"),
        InputDeviceKind.TouchCandidate => TestEngineer.Core.Localization.Loc.T("触控候选"),
        InputDeviceKind.KeySwitch => TestEngineer.Core.Localization.Loc.T("按键/开关"),
        _ => TestEngineer.Core.Localization.Loc.T("其他输入"),
    };

    public string AxisSummary =>
        AxisXRange is not null && AxisYRange is not null
            ? $"X[{AxisXRange}] · Y[{AxisYRange}]"
            : (AxisXRange ?? AxisYRange ?? "—");
}

public sealed record InputSnapshot(
    DriverCaptureMeta Meta,
    DriverFieldStatus Status,
    string StatusMessage,
    IReadOnlyList<InputDeviceEntry> Devices,
    string RawGetEventInfo,
    string RawProcInputDevices);

// ================= 5. Sensor =================

public sealed record SensorInfoEntry(
    string Handle,
    string Name,
    string Vendor,
    string StringType,
    int? TypeNumber,
    string WakeUpMode,
    string ReportingMode,
    string RateSummary,
    string Permission,
    bool IsActive,
    int ActiveConnectionsCount,
    string? SelectedSamplingMs,
    string LatestSampleSummary,
    string SampleStatus,
    string RawBlock);

public sealed record SensorClientConnection(
    int ConnectionNumber,
    string PackageOrClass,
    int? Uid,
    string OperatingMode,
    IReadOnlyList<string> SensorSummaries);

public sealed record SensorSamplePoint(
    int Index,
    string KernelTimestamp,
    string WallTime,
    string ValuesText);

public sealed record SensorEventGroup(
    string SensorName,
    int DeclaredCount,
    bool IsMasked,
    IReadOnlyList<SensorSamplePoint> Samples);

public sealed record SensorRegistrationEntry(
    string WallTime,
    bool IsRegister,
    string Handle,
    int? Pid,
    int? Uid,
    string SamplingPeriod,
    string BatchingPeriod,
    string SensorName,
    string PackageOrClient)
{
    public string ActionLabel => IsRegister ? TestEngineer.Core.Localization.Loc.T("注册 (+)") : TestEngineer.Core.Localization.Loc.T("注销 (-)");
}

public sealed record SensorServiceReport(
    DriverCaptureMeta Meta,
    DriverFieldStatus Status,
    string CapturedHeader,
    int TotalHwSensors,
    string Mode,
    string SensorPrivacy,
    string WakeLockStatus,
    IReadOnlyList<SensorInfoEntry> Sensors,
    IReadOnlyList<SensorClientConnection> ActiveConnections,
    IReadOnlyList<SensorEventGroup> RecentEvents,
    IReadOnlyList<SensorRegistrationEntry> Registrations,
    string RawOutput);

// ================= 6. Audio / TinyALSA =================

public sealed record SoundCardEntry(
    int CardId,
    string ShortName,
    string LongName,
    string Source);

public sealed record PcmEndpointEntry(
    int CardId,
    int DeviceId,
    string Name,
    bool SupportsPlayback,
    bool SupportsCapture,
    string? PlaybackNode,
    string? CaptureNode,
    string PermissionsNote)
{
    public string IdLabel => $"card {CardId} · dev {DeviceId}";

    public string DirectionLabel => (SupportsPlayback, SupportsCapture) switch
    {
        (true, true) => TestEngineer.Core.Localization.Loc.T("播放 + 录制"),
        (true, false) => TestEngineer.Core.Localization.Loc.T("仅播放 (p)"),
        (false, true) => TestEngineer.Core.Localization.Loc.T("仅录制 (c)"),
        _ => TestEngineer.Core.Localization.Loc.T("未知"),
    };
}

public sealed record TinyMixControl(
    int CardId,
    int CtlId,
    string ControlType,
    int NumValues,
    string Name,
    string CurrentValue,
    IReadOnlyList<string> EnumOptions,
    string? RangeHint = null,
    string? BaselineValue = null)
{
    public bool HasDiff => BaselineValue is not null && !string.Equals(CurrentValue, BaselineValue, StringComparison.Ordinal);

    public string DiffSummary => HasDiff ? TestEngineer.Core.Localization.Loc.F($"基准: {BaselineValue} → 当前: {CurrentValue}") : CurrentValue;
}

public sealed record AudioRouteStep(
    int CardId,
    string TargetControl,
    string TargetValue,
    string? OriginalValue = null,
    string? ReadbackValue = null,
    bool Executed = false,
    bool Succeeded = false,
    string? ErrorMessage = null);

public sealed record AudioRouteBatchResult(
    bool Succeeded,
    IReadOnlyList<AudioRouteStep> Steps,
    string SummaryMessage);

/// <summary>远端音频会话身份令牌（严格隔离本会话启动的 tinyplay/tinycap 进程与临时目录）。</summary>
public sealed record RemoteAudioSession(
    string SessionId,
    string Serial,
    string? BootId,
    bool IsCapture,
    string RemoteDirectory,
    string RemoteWavPath,
    int RemotePid,
    string ProcStartIdentity,
    DateTimeOffset StartedAt);

/// <summary>RIFF/WAVE chunk 级完整性诊断结果。</summary>
public sealed record WavInspectionResult(
    bool IsValidRiffWave,
    ushort AudioFormat,
    ushort Channels,
    uint SampleRate,
    ushort BitsPerSample,
    ushort BlockAlign,
    long DeclaredDataBytes,
    long ActualAvailableDataBytes,
    int DataChunkOffset,
    bool HasExtraChunksAfterData,
    bool HasTruncatedFrame,
    bool NeedsHeaderRepair,
    bool CanDeterministicallyRepair,
    string DiagnosticMessage);

public sealed record AudioCaptureFinalizeResult(
    bool Succeeded,
    string OriginalFilePath,
    string? RepairedCopyPath,
    WavInspectionResult? Inspection,
    string SummaryMessage);

public sealed record AudioSnapshot(
    DriverCaptureMeta Meta,
    DriverFieldStatus CardsStatus,
    TinyMixSyntax DetectedSyntax,
    string? TinyMixPath,
    IReadOnlyList<SoundCardEntry> Cards,
    IReadOnlyList<PcmEndpointEntry> Endpoints,
    string DevSndListing,
    string RawOutput);
