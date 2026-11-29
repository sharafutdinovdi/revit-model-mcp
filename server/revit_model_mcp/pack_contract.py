from typing import Final, Literal, NotRequired, TypedDict

PACK_REVIEW: Final = "pack-review"
PACK_APPLY: Final = "pack-apply"
PACK_DESCRIBE: Final = "pack-describe"
PACK_EXPORT: Final = "pack-export"
PACK_RUN_PREPARE: Final = "pack-run-prepare"
PACK_RUN_QUEUE: Final = "pack-run-queue"
PACK_FORMAT: Final = "revit-model-mcp/tool-pack"
PACK_MEMBER_FORMAT: Final = "revit-model-mcp/tool"
PACK_FORMAT_VERSION: Final = 2


class PackManifest(TypedDict):
    id: str
    name: str
    version: str
    minProductVersion: str
    publisher: str
    description: str
    revitYears: list[int]
    publisherUrl: NotRequired[str]
    homepage: NotRequired[str]
    support: NotRequired[str]
    licence: NotRequired[str]
    aiInstruction: NotRequired[str]
    icon16: NotRequired[str]
    icon32: NotRequired[str]


class ToolFormColumn(TypedDict):
    name: str
    type: Literal["text", "number", "integer", "boolean"]
    required: bool


class ToolFormBlock(TypedDict):
    kind: Literal["file", "table", "elements", "options", "preview"]
    name: str
    label: str
    extensions: NotRequired[list[Literal[".csv", ".xlsx"]]]
    direction: NotRequired[Literal["in", "out"]]
    category: NotRequired[str]
    choices: NotRequired[list[str | int | float | bool]]
    default: NotRequired[str | int | float | bool]
    required: NotRequired[bool]
    file: NotRequired[str]
    sheet: NotRequired[str]
    columns: NotRequired[list[ToolFormColumn]]
    uniqueKey: NotRequired[str]


class PackExchangeMember(TypedDict):
    format: Literal["revit-model-mcp/tool"]
    formatVersion: Literal[2]
    name: str
    label: str
    description: str
    mode: Literal["read", "action"]
    testedRevitYears: list[int]
    transaction: Literal["auto", "group"]
    parameters: str
    code: str
    fingerprint: str
    form: NotRequired[list[ToolFormBlock]]
    icon16: NotRequired[str]
    icon32: NotRequired[str]


class PackExchange(TypedDict):
    format: Literal["revit-model-mcp/tool-pack"]
    formatVersion: Literal[2]
    pack: PackManifest
    tools: list[PackExchangeMember]
    fingerprint: str


class PackIdentity(TypedDict):
    id: str
    version: str
    fingerprint: str


class PackReviewMember(TypedDict):
    originalName: str
    finalName: str
    locallyModified: bool
    disposition: str
    before: NotRequired[PackExchangeMember]
    after: NotRequired[PackExchangeMember]


class PackDiffMember(TypedDict):
    originalName: str
    change: Literal["added", "removed", "changed", "unchanged"]
    locallyModified: bool
    changedFields: list[str]
    before: NotRequired[PackExchangeMember]
    after: NotRequired[PackExchangeMember]


class PackDiff(TypedDict):
    before: PackIdentity
    after: PackIdentity
    beforeManifest: PackManifest
    afterManifest: PackManifest
    changedFields: list[str]
    members: list[PackDiffMember]


class PackArtifact(TypedDict):
    artifactId: str
    name: str
    sha256: str
    bytes: int


class PackReview(TypedDict):
    operation: str
    status: str
    members: list[PackReviewMember]
    warnings: list[str]
    partial: bool
    skipped: list[str]
    skippedCount: int
    identity: NotRequired[PackIdentity]
    manifest: NotRequired[PackManifest]
    installed: NotRequired[PackIdentity]
    publisherTrust: NotRequired[str]
    revitYear: NotRequired[int]
    compatible: NotRequired[bool]
    downgrade: NotRequired[bool]
    diff: NotRequired[PackDiff]
    reviewArtifact: NotRequired[PackArtifact]


class PackReceipt(TypedDict):
    operation: str
    status: str
    identity: PackIdentity
    finalNames: list[str]
    preservedNames: list[str]
    removedNames: list[str]
    retainedLooseNames: list[str]
    ribbonRefresh: NotRequired[str]


class PackSource(TypedDict, total=False):
    packId: str
    file: PackArtifact
    sha256: str


class PackReviewRequest(TypedDict):
    operation: Literal["install", "remove", "diff"]
    source: NotRequired[PackSource]
    before: NotRequired[PackSource]
    after: NotRequired[PackSource]
    allowDowngrade: NotRequired[bool]
    replaceModified: NotRequired[list[str]]


class PackReviewResponse(TypedDict):
    status: str
    review: NotRequired[PackReview]
    reviewId: NotRequired[str]
    confirmToken: NotRequired[str]
    transferId: NotRequired[str]
    jobId: NotRequired[str]


class PackApplyRequest(TypedDict):
    reviewId: str
    confirmToken: str


class PackApplyResponse(TypedDict):
    status: str
    receipt: NotRequired[PackReceipt]
    jobId: NotRequired[str]


class PackDescribeRequest(TypedDict):
    destinationName: str
    destinationBinding: str
    packId: NotRequired[str]
    pack: NotRequired[PackManifest]
    tools: NotRequired[list[str]]


class PackDescribeResponse(TypedDict):
    status: str
    review: NotRequired[PackReview]
    reviewId: NotRequired[str]
    confirmToken: NotRequired[str]
    jobId: NotRequired[str]
    destinationName: NotRequired[str]
    privateDataFindings: NotRequired[list[str]]
    scanComplete: NotRequired[bool]


class PackExportRequest(TypedDict):
    reviewId: str
    confirmToken: str
    destinationBinding: str


class PackExportResponse(TypedDict):
    status: str
    receipt: NotRequired[PackReceipt]
    artifact: NotRequired[PackArtifact]
    jobId: NotRequired[str]


class PackRunInputDigest(TypedDict):
    inputName: str
    sha256: str
    extension: Literal[".csv", ".xlsx"]


class PackRunStagedInput(TypedDict):
    inputName: str
    file: PackArtifact


class PackFileRunPrepareRequest(TypedDict):
    name: str
    argumentsJson: str
    dryRun: bool
    inputFiles: list[PackRunInputDigest]
    revision: NotRequired[str]
    documentId: NotRequired[str]
    maxSeconds: NotRequired[int]
    previewId: NotRequired[str]
    confirmToken: NotRequired[str]


class PackFileRunPrepareResponse(TypedDict):
    status: str
    preparationId: NotRequired[str]
    transferId: NotRequired[str]
    documentId: NotRequired[str]
    jobId: NotRequired[str]
    confirmToken: NotRequired[str]


class PackFileRunQueueRequest(TypedDict):
    preparationId: str
    inputFiles: list[PackRunStagedInput]


class PackFileRunQueueResponse(TypedDict):
    status: str
    jobId: NotRequired[str]
