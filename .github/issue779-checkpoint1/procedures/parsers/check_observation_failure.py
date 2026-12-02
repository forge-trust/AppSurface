"""Pure data validation for v4 Observation failure records."""

ENUMS = {
    "EvidenceControlOperation": [
        'Ready', 'Stop', 'Wait', 'Exit', 'Run', 'Artifacts', 'Artifact', 'ApplicationStart',
        'ResourceWait',
    ],
    "EvidenceNativeObservationErrorKind": [
        'Unknown', 'Admission', 'Accounts', 'OutputPipe', 'ControlLine', 'Cancelled', 'Timeout',
        'Io', 'AccessDenied', 'Unsupported', 'Disposed', 'Argument', 'InvalidData',
        'InvalidOperation',
    ],
    "EvidenceNativeObservationPhase": [
        'Unknown', 'CallerCancellation', 'ProtectedInput', 'JobDeadline', 'BackendConnect',
        'OwnerActivation', 'Plan', 'AccountCreate', 'WorkspaceCreate', 'ListenerBind',
        'WorkerCreate', 'WorkerStart', 'ServerCreate', 'ServerLifetime', 'ServerRun',
        'ServerCompletion', 'WorkerExit', 'WorkerStop', 'WorkerCompletion', 'BeginTeardown',
        'Custody', 'FileVerification', 'CleanupBegin', 'ServerCancel', 'ListenerClose',
        'ServerJoin', 'WorkerJoin', 'CleanupCustody', 'AccountsClose', 'WorkerClose',
        'CustodyClose', 'WorkspaceClose', 'OwnerFinalCheck', 'ServerLifetimeClose', 'JobClose',
        'OwnerClose', 'InputClose', 'BackendClose', 'FinalDeadline', 'ResultCheck',
    ],
    "LinuxAccountPreparationStage": [
        'Unknown', 'NamesAbsent', 'ReserveUtility', 'UtilityCreate', 'UtilityExecute',
        'IdentityRead', 'OwnershipVerify', 'CleanupCheck', 'CleanupNameCheck', 'CleanupUtility',
        'FinalNamesAbsent', 'FinalOwnershipCheck',
    ],
    "LinuxAccountUtilityStage": [
        'Unknown', 'OwnerCheck', 'Pipes', 'BackendConnect', 'Recipe', 'Start', 'CloseWrites',
        'UnitRead', 'TerminalCheck', 'ObservationDelay', 'BeginTeardown', 'Stop', 'GroupRead',
        'OutputJoin', 'PipeDispose', 'BackendDispose', 'PhysicalSettlement', 'FinalOwnerCheck',
    ],
    "LinuxControlFailureStage": [
        'Unknown', 'PeerCheck', 'WorkerExitTask', 'RequestLifetime', 'AcceptLoop',
        'HandlerJoin', 'CapacityWait', 'Accept', 'AcceptJoin', 'ControlRegistration',
        'HandlerDispatch', 'RequestRead', 'RequestClassify', 'CleanupRegistration', 'Stop',
        'WaitJoin', 'ReplyGate', 'ReadyAuthorization', 'ReadyClaim', 'ReadyData',
        'ResponseData', 'WaitClaim', 'ExitClaim', 'ResponseWrite', 'ConnectionRelease',
        'PostWriteCheck', 'ReplyCommit', 'HandlerFailureCommit', 'ReplyGateRelease',
        'ControlRelease', 'CleanupRegistrationClose', 'ExitCommit', 'AcceptCancel',
        'ListenerClose', 'PendingAcceptJoin', 'HandlersJoin', 'DescendantsStop', 'ControlsJoin',
        'FinalCancellation', 'CleanupBound', 'OwnerCheck', 'ProtocolIncomplete',
        'WorkerTerminalTaskCompleted', 'ReplyGateClose', 'ListenerState',
        'ListenerCancellation', 'ListenerWorkspace', 'ListenerParent', 'ListenerSocketMetadata',
        'ListenerSocketName', 'ListenerEndpoint', 'ListenerWorkerSelection',
        'ListenerOwnerIdentity', 'ListenerWorkerIdentity', 'ListenerDescriptor',
        'ListenerNativeAccept', 'ListenerAcceptedPeer', 'ProcessState', 'ProcessSelection',
        'ProcessExpectedSample', 'ProcessExpectedPid', 'ProcessExpectedStartTime',
        'ProcessExpectedLiveState', 'ProcessExpectedUid', 'ProcessExpectedGid',
        'ProcessExpectedCgroup', 'ProcessInitialContinuity', 'ProcessRepeatedContinuity',
        'ProcessReadContinuity', 'ProcessRetainedProcRoot', 'ProcessRetainedProcess',
        'ProcessRetainedStatus', 'ProcessRetainedStat', 'ProcessRetainedCgroup',
        'ProcessNamedProcRoot', 'ProcessNamedProcess', 'ProcessNamedStatus', 'ProcessNamedStat',
        'ProcessNamedCgroup', 'ProcessFirstStatRead', 'ProcessFirstStatParse',
        'ProcessStatusRead', 'ProcessStatusParse', 'ProcessCgroupRead', 'ProcessCgroupParse',
        'ProcessLastStatRead', 'ProcessLastStatParse', 'ProcessFileSystemInspect',
        'ProcessFileSystemType', 'ProcessDirectoryStat', 'ProcessDirectoryInode',
        'ProcessDirectoryType', 'ProcessRetainedProcessDeviceMajor',
        'ProcessRetainedProcessDeviceMinor', 'ProcessRetainedProcessInode',
        'ProcessRetainedProcessUid', 'ProcessRetainedProcessGid', 'ProcessRetainedProcessMode',
        'ProcessRetainedProcessMetadata', 'ListenerAdmissionDrain', 'ListenerSocketClose',
        'ListenerNamedSocketClose', 'ListenerParentClose',
        'ListenerNativeAcceptOperationAborted', 'ListenerNativeAcceptInterrupted',
        'ListenerNativeAcceptConnectionAborted', 'ListenerNativeAcceptSocketOther',
        'ListenerAcceptedClose',
    ],
    "LinuxCustodyNodeKind": [
        'Generation', 'Control', 'Broker', 'Output', 'RawResults', 'Slot', 'Descriptor',
        'Socket', 'Plan', 'Manifest', 'Summary',
    ],
    "LinuxCustodyOperation": [
        'Unknown', 'Platform', 'Settlement', 'AccountOwner', 'NodeSelection', 'Open',
        'RetainedStat', 'AncestorPolicy', 'OriginalPolicy', 'BaselineComparison', 'NamedOpen',
        'NamedStat', 'NamedComparison', 'InventoryRead', 'InventoryDecode', 'InventoryPolicy',
        'InventoryComparison', 'HashRead', 'HashEof', 'HashFinalize', 'HashComparison', 'Chown',
        'Chmod', 'TerminalPolicy', 'OriginalOwnerClose', 'FileRead', 'FileVerification',
        'AccountRelease', 'RootRecheck', 'Cancellation', 'HolderState', 'OwnerIdentity',
    ],
    "LinuxRunAccountFailure": [
        'InvalidData', 'IdentityMismatch', 'NssFailed', 'UnsupportedPlatform',
        'OperationFailed', 'CleanupFailed',
    ],
    "LinuxRunAccountOperation": [
        'CreateUser', 'CreateResultsGroup', 'DeleteUser', 'DeleteGroup',
    ],
    "LinuxSystemdStartError": [
        'Other', 'AccessDenied', 'InvalidArgs', 'NoReply', 'ServiceUnknown', 'UnknownMethod',
        'UnitExists', 'LoadFailed', 'NoSuchUnit',
    ],
    "SupervisionCustodyFailure": [
        'None', 'Cancelled', 'SettlementValidationFailed', 'PreflightFailed', 'MutationFailed',
        'LocalCloseFailed', 'FinalNativeRecheckFailed',
    ],
}

CODES = frozenset(
    (
        'ASEVD402',
        'ASEVD404',
        'ASEVD407',
        'ASEVD409',
        'ASEVD410',
        'ASEVD420',
        'ASEVD421',
    )
)
def exact_object(value, keys, *, require):
    require(type(value) is dict and set(value) == set(keys))


def enum_data(value, name, *, require, nullable=False):
    require(value is None and nullable or type(value) is str and value in ENUMS[name])


def code_data(value, *, require):
    require(value is None or type(value) is str and value in CODES)


def family(value, *, require):
    enum_data(value["error_kind"], "EvidenceNativeObservationErrorKind", require=require)
    code_data(value["diagnostic_code"], require=require)


def validate_failure(value, *, require):
    """Validate the exact v4 failure projection using the caller's rejection policy."""
    exact_object(
        value,
        (
            "schema",
            "phase",
            "error_kind",
            "diagnostic_code",
            "account_failure",
            "control_failure",
            "custody_failure",
        ),
        require=require,
    )
    require(value["schema"] == "evidence-native-observation-failure-v4")
    enum_data(value["phase"], "EvidenceNativeObservationPhase", require=require)
    family(value, require=require)

    account = value["account_failure"]
    if account is not None:
        exact_object(
            account,
            (
                "preparation_stage",
                "utility_stage",
                "operation",
                "error_kind",
                "diagnostic_code",
                "account_code",
                "exec_main_code",
                "exec_main_status",
                "dbus_category",
            ),
            require=require,
        )
        enum_data(account["preparation_stage"], "LinuxAccountPreparationStage", require=require)
        enum_data(account["utility_stage"], "LinuxAccountUtilityStage", require=require)
        enum_data(account["operation"], "LinuxRunAccountOperation", require=require, nullable=True)
        family(account, require=require)
        enum_data(account["account_code"], "LinuxRunAccountFailure", require=require, nullable=True)
        enum_data(account["dbus_category"], "LinuxSystemdStartError", require=require, nullable=True)
        code, status = account["exec_main_code"], account["exec_main_status"]
        require(
            code is None and status is None
            or type(code) is int and 1 <= code <= 6
            and type(status) is int and 0 <= status <= 255
        )

    control = value["control_failure"]
    if control is not None:
        require(value["phase"] in ("ServerRun", "ServerCompletion"))
        exact_object(control, ("stage", "operation", "error_kind", "diagnostic_code"), require=require)
        enum_data(control["stage"], "LinuxControlFailureStage", require=require)
        enum_data(control["operation"], "EvidenceControlOperation", require=require, nullable=True)
        family(control, require=require)

    custody = value["custody_failure"]
    if custody is not None:
        require(value["phase"] in ("Custody", "CleanupCustody", "FileVerification", "AccountsClose"))
        exact_object(
            custody,
            ("procedure", "node_kind", "operation", "error_kind", "diagnostic_code"),
            require=require,
        )
        enum_data(custody["procedure"], "SupervisionCustodyFailure", require=require)
        enum_data(custody["node_kind"], "LinuxCustodyNodeKind", require=require, nullable=True)
        enum_data(custody["operation"], "LinuxCustodyOperation", require=require)
        family(custody, require=require)

    return value
