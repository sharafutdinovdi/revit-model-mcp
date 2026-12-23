import base64
import decimal
import hashlib
import json
import math
import re
import struct
import unicodedata
import urllib.parse
import zlib
from dataclasses import dataclass
from typing import Any, Final, Literal, NoReturn, NotRequired, TypedDict

PACK_REVIEW: Final = "pack-review"
PACK_APPLY: Final = "pack-apply"
PACK_DESCRIBE: Final = "pack-describe"
PACK_EXPORT: Final = "pack-export"
PACK_RUN_PREPARE: Final = "pack-run-prepare"
PACK_RUN_QUEUE: Final = "pack-run-queue"
PACK_FORMAT: Final = "revit-model-mcp/tool-pack"
PACK_MEMBER_FORMAT: Final = "revit-model-mcp/tool"
PACK_FORMAT_VERSION: Final = 2


class PackManifestSource(TypedDict):
    repository: str
    path: str
    commit: str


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
    capabilities: NotRequired[list[Literal["read", "action", "file-io", "csharp-code"]]]
    source: NotRequired[PackManifestSource]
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
    tests: NotRequired[str]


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


# Pack file validation and fingerprinting. Mirrors ToolShare, PackManifest and PackCanonicalJson in the
# C# Core library. Anything this section does not recognize is invalid, never valid. The add-in stays
# the authority: it re-validates a pack before it installs it.

PACK_MAX_BYTES: Final = 16 * 1024 * 1024
PACK_MAX_TOOLS: Final = 100
PACK_CAPABILITIES: Final = ("read", "action", "file-io", "csharp-code")
_MAX_SOURCE_BYTES: Final = 256 * 1024
_MAX_ICON_BYTES: Final = 64 * 1024
_MAX_INT32: Final = 2**31 - 1
_INT64_MIN: Final = -(2**63)
_INT64_MAX: Final = 2**63 - 1

_PACK_ID = re.compile(r"[a-z0-9]+(?:-[a-z0-9]+)*\.[a-z0-9]+(?:-[a-z0-9]+)*")
_SEMVER = re.compile(
    r"(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)"
    r"(?:-((?:[0-9A-Za-z-]+\.)*[0-9A-Za-z-]+))?(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?"
)
_TOOL_NAME = re.compile(r"[a-z][a-z0-9_]{2,47}")
_RESERVED_NAME = re.compile(r"con|prn|aux|nul|(?:com|lpt)[1-9]")
_COMMIT = re.compile(r"[0-9a-f]{40}")


class PackFileError(ValueError):
    """The pack file is not valid. The message is safe to show to the user."""


@dataclass(frozen=True)
class PackSummary:
    id: str
    version: str
    name: str
    capabilities: tuple[str, ...]
    tool_count: int
    fingerprint: str


class _Number:
    """A JSON number kept as its source token, like JsonNumber in the C# reader."""

    __slots__ = ("text",)

    def __init__(self, text: str) -> None:
        self.text = text


def _fail(message: str) -> NoReturn:
    raise PackFileError(message)


def _utf16_length(text: str) -> int:
    return len(text) + sum(1 for character in text if ord(character) > 0xFFFF)


def _display_text(text: object) -> str:
    if not isinstance(text, str):
        _fail("Tool exchange text is required.")
    for character in text:
        code = ord(character)
        if (
            code in (0x2028, 0x2029)
            or unicodedata.category(character) in ("Cc", "Cf", "Cs")
            and character not in "\r\n\t"
        ):
            if 0xD800 <= code <= 0xDFFF:
                _fail("Tool exchange text contains invalid Unicode.")
            _fail("Tool exchange text contains characters that cannot be shown safely.")
    return text


def _normalize_text(text: object) -> str:
    return _display_text(text).replace("\r\n", "\n").replace("\r", "\n")


def _text(text: object, limit: int, multiline: bool = False) -> str:
    value = _display_text(text)
    if (
        not value.strip()
        or _utf16_length(value) > limit
        or any(
            unicodedata.category(character) == "Cc" and not (multiline and character in "\r\n\t")
            for character in value
        )
    ):
        _fail(f"Pack metadata must contain 1 to {limit} printable characters.")
    return value


def _reject_format(text: str) -> None:
    if any(unicodedata.category(character) == "Cf" for character in text):
        _fail("Unicode Format characters are not allowed in tool definitions.")


def _version(value: str) -> None:
    match = _SEMVER.fullmatch(value) if len(value) <= 80 else None
    if match is None or any(
        len(part) > 1 and part[0] == "0" and part.isascii() and part.isdigit()
        for part in (match.group(1) or "").split(".")
    ):
        _fail("Pack versions must contain a SemVer 2 version of at most 80 characters.")


def _https_url(value: str) -> None:
    _text(value, 2048)
    try:
        parts = urllib.parse.urlsplit(value)
        host = parts.hostname
    except ValueError:
        _fail("Pack URLs must be absolute HTTPS URLs without credentials.")
    authority = value[8:].split("/", 1)[0].split("?", 1)[0].split("#", 1)[0]
    if (
        not value.startswith("https://")
        or not value.isascii()
        or any(character in value for character in ' \\"<>^`{|}')
        or re.search(r"%(?![0-9A-Fa-f]{2})", value)
        or not host
        or "@" in authority
    ):
        _fail("Pack URLs must be absolute HTTPS URLs without credentials.")


def _exact_integer(token: str) -> int | None:
    """The value of a JSON number token that is an exact Int64, else None."""
    if re.fullmatch(r"-?[0-9]+", token):
        value = int(token)
        if _INT64_MIN <= value <= _INT64_MAX:
            return value
    marker = min((i for i in (token.find("e"), token.find("E")) if i >= 0), default=-1)
    mantissa = token if marker < 0 else token[:marker]
    negative = mantissa[0] == "-"
    point = mantissa.find(".")
    digits = (mantissa[1:] if negative else mantissa).replace(".", "").lstrip("0")
    if not digits:
        return 0
    exponent = 0
    if marker >= 0:
        exponent = int(token[marker + 1 :])
        if not -(2**31) <= exponent <= _MAX_INT32:
            return None
    significant = digits.rstrip("0")
    scale = (
        exponent - (0 if point < 0 else len(mantissa) - point - 1) + len(digits) - len(significant)
    )
    if scale < 0 or scale + len(significant) > 19:
        return None
    value = int(("-" if negative else "") + significant + "0" * scale)
    return value if _INT64_MIN <= value <= _INT64_MAX else None


def _read_double(token: str) -> float:
    number = float(token)
    if math.isinf(number) or math.isnan(number):
        _fail("Tool exchange numbers must be finite.")
    return number


def _canonical_double(value: float) -> str:
    if value == 0:
        return "0"
    formatted = repr(abs(value))
    marker = formatted.find("e")
    significand = formatted if marker < 0 else formatted[:marker]
    point = significand.find(".")
    digits = significand.replace(".", "")
    exponent = (0 if marker < 0 else int(formatted[marker + 1 :])) - (
        0 if point < 0 else len(significand) - point - 1
    )
    digits = digits.lstrip("0")
    significant = digits.rstrip("0")
    exponent += len(digits) - len(significant)
    decimal_point = len(significant) + exponent
    if 0 < decimal_point <= 21:
        result = (
            significant[:decimal_point] + "." + significant[decimal_point:]
            if decimal_point < len(significant)
            else significant + "0" * (decimal_point - len(significant))
        )
    elif -6 < decimal_point <= 0:
        result = "0." + "0" * -decimal_point + significant
    else:
        result = (
            significant[0]
            + ("." + significant[1:] if len(significant) > 1 else "")
            + "e"
            + ("+" if decimal_point > 0 else "")
            + str(decimal_point - 1)
        )
    return "-" + result if value < 0 else result


def _canonical_number(token: str) -> str:
    exact = _exact_integer(token)
    return str(exact) if exact is not None else _canonical_double(_read_double(token))


def _write_string(value: str) -> str:
    out = ['"']
    for character in value:
        if character == '"':
            out.append('\\"')
        elif character == "\\":
            out.append("\\\\")
        elif character == "\n":
            out.append("\\n")
        elif character == "\r":
            out.append("\\r")
        elif character == "\t":
            out.append("\\t")
        elif character < " ":
            out.append(f"\\u{ord(character):04x}")
        else:
            out.append(character)
    out.append('"')
    return "".join(out)


def _write(value: object) -> str:
    """Compact canonical JSON: ordinal key order, canonical numbers, minimal string escapes."""
    if value is None:
        return "null"
    if isinstance(value, bool):
        return "true" if value else "false"
    if isinstance(value, dict):
        keys = sorted(value, key=lambda key: key.encode("utf-16-be"))
        return "{" + ",".join(f"{_write_string(key)}:{_write(value[key])}" for key in keys) + "}"
    if isinstance(value, (list, tuple)):
        return "[" + ",".join(_write(item) for item in value) + "]"
    if isinstance(value, _Number):
        return _canonical_number(value.text)
    if isinstance(value, float):
        return _canonical_double(value)
    if isinstance(value, int):
        return str(value)
    if isinstance(value, str):
        return _write_string(value)
    _fail("Unsupported value in the canonical form.")


def _fingerprint(value: object) -> str:
    try:
        return hashlib.sha256(_write(value).encode("utf-8")).hexdigest()
    except UnicodeEncodeError:
        _fail("Tool exchange text contains invalid Unicode.")


def _reject_constant(_name: str) -> NoReturn:
    _fail("Tool file must contain one complete JSON value.")


def _object_pairs(pairs: list[tuple[str, object]]) -> dict[str, object]:
    result: dict[str, object] = {}
    for key, value in pairs:
        if key in result:
            _fail("Tool exchange JSON contains duplicate properties.")
        result[key] = value
    return result


def _check_depth(value: object, depth: int, limit: int) -> None:
    if depth >= limit:
        _fail("Tool exchange JSON is nested too deeply.")
    if isinstance(value, dict):
        for item in value.values():
            _check_depth(item, depth + 1, limit)
    elif isinstance(value, list):
        for item in value:
            _check_depth(item, depth + 1, limit)


def _parse(text: str, depth: int = 12) -> object:
    try:
        value = json.loads(
            text,
            parse_int=_Number,
            parse_float=_Number,
            parse_constant=_reject_constant,
            object_pairs_hook=_object_pairs,
        )
    except (ValueError, RecursionError) as error:
        if isinstance(error, PackFileError):
            raise
        raise PackFileError("Tool file must contain one complete JSON value.") from error
    _check_depth(value, 0, depth)
    return value


def _fields(value: object, required: tuple[str, ...], *optional: str) -> dict[str, object]:
    if (
        not isinstance(value, dict)
        or any(key not in value for key in required)
        or any(item is None or key not in (*required, *optional) for key, item in value.items())
    ):
        _fail("Tool exchange object has missing, unknown or null fields.")
    return value


def _string(fields: dict[str, object], name: str) -> str:
    value = fields.get(name)
    if not isinstance(value, str):
        _fail(f"Invalid {name} field.")
    return value


def _optional(fields: dict[str, object], name: str, kind: type) -> Any:
    if name not in fields:
        return None
    value = fields[name]
    if not isinstance(value, kind):
        _fail(f"Invalid {name} field.")
    return value


def _integer(value: object) -> int:
    if (
        not isinstance(value, _Number)
        or not (value.text.isascii() and value.text.isdigit())
        or int(value.text) > _MAX_INT32
    ):
        _fail("Expected a nonnegative integer.")
    return int(value.text)


def _integers(fields: dict[str, object], name: str) -> list[int]:
    value = fields.get(name)
    if not isinstance(value, list):
        _fail(f"Invalid {name} field.")
    return [_integer(item) for item in value]


# PNG icons.

_PNG_COLOURS = {0: (1, 2, 4, 8, 16), 2: (8, 16), 3: (1, 2, 4, 8), 4: (8, 16), 6: (8, 16)}
_PNG_CHANNELS = {0: 1, 2: 3, 3: 1, 4: 2, 6: 4}


def _validate_png(value: str, size: int) -> None:
    invalid = PackFileError("Pack icon contains invalid PNG structure or data.")
    if not value or len(value) > ((_MAX_ICON_BYTES + 2) // 3) * 4 or len(value) % 4 != 0:
        _fail("Pack icon must contain bounded canonical Base64.")
    try:
        data = base64.b64decode(value, validate=True)
    except ValueError:
        _fail("Pack icon is not valid Base64.")
    if base64.b64encode(data).decode("ascii") != value:
        _fail("Pack icon must use canonical Base64.")
    if len(data) > _MAX_ICON_BYTES:
        _fail("Pack icon exceeds 64 KiB.")
    if (
        len(data) < 45
        or data[:16] != b"\x89PNG\r\n\x1a\n\x00\x00\x00\rIHDR"
        or struct.unpack(">II", data[16:24]) != (size, size)
    ):
        _fail(f"Pack icon must be a {size} by {size} PNG.")
    depth, colour = data[24], data[25]
    if depth not in _PNG_COLOURS.get(colour, ()):
        raise invalid
    if data[26] != 0 or data[27] != 0 or data[28] > 1 or not _png_crc(data, 12, 17):
        raise invalid
    channels = _PNG_CHANNELS[colour]
    pixels = bytearray()
    saw_data = closed_data = saw_transparency = False
    palette = 0
    offset = 33
    while offset <= len(data) - 12:
        length = struct.unpack(">I", data[offset : offset + 4])[0]
        if length > len(data) - offset - 12:
            raise invalid
        kind = data[offset + 4 : offset + 8]
        if not all(65 <= b <= 90 or 97 <= b <= 122 for b in kind):
            raise invalid
        if data[offset + 6] & 32 or not _png_crc(data, offset + 4, length + 4):
            raise invalid
        if saw_data and kind != b"IDAT":
            closed_data = True
        payload = data[offset + 8 : offset + 8 + length]
        if kind == b"PLTE":
            if (
                saw_data
                or palette
                or saw_transparency
                or colour in (0, 4)
                or length < 3
                or length > 768
                or length % 3
                or (colour == 3 and length // 3 > 1 << depth)
            ):
                raise invalid
            palette = length // 3
        elif kind == b"IDAT":
            if closed_data or (colour == 3 and palette == 0):
                raise invalid
            saw_data = True
            pixels += payload
        elif kind == b"IEND":
            if length or not saw_data or offset + 12 != len(data):
                raise invalid
            _png_image(bytes(pixels), size, depth * channels, data[28] != 0)
            return
        elif kind == b"tRNS":
            if (
                saw_data
                or saw_transparency
                or not (
                    (colour == 0 and length == 2)
                    or (colour == 2 and length == 6)
                    or (colour == 3 and 0 < length <= palette)
                )
            ):
                raise invalid
            saw_transparency = True
        elif kind in (b"iCCP", b"zTXt", b"iTXt") or not data[offset + 4] & 32:
            raise invalid
        offset += length + 12
    raise invalid


def _png_crc(data: bytes, start: int, length: int) -> bool:
    end = start + length
    return zlib.crc32(data[start:end]) == struct.unpack(">I", data[end : end + 4])[0]


def _png_image(stream: bytes, size: int, bits_per_pixel: int, interlaced: bool) -> None:
    invalid = PackFileError("Pack icon contains invalid PNG structure or data.")
    passes = (
        [(0, 0, 8, 8), (4, 0, 8, 8), (0, 4, 4, 8), (2, 0, 4, 4), (0, 2, 2, 4), (1, 0, 2, 2)]
        + [(0, 1, 1, 2)]
        if interlaced
        else [(0, 0, 1, 1)]
    )
    rows: list[int] = []
    for left, top, horizontal, vertical in passes:
        width = (size - left + horizontal - 1) // horizontal
        rows.extend([1 + (width * bits_per_pixel + 7) // 8] * len(range(top, size, vertical)))
    if len(stream) < 6 or stream[0] & 15 != 8 or stream[0] >> 4 > 7:
        raise invalid
    if (stream[0] * 256 + stream[1]) % 31 != 0 or stream[1] & 32:
        raise invalid
    expected = sum(rows)
    inflater = zlib.decompressobj()
    try:
        pixels = inflater.decompress(stream, expected + 1)
        pixels += inflater.flush()
    except zlib.error as error:
        raise PackFileError("Pack icon contains invalid PNG compression.") from error
    if not inflater.eof or inflater.unused_data or len(pixels) != expected:
        raise invalid
    position = 0
    for row in rows:
        if pixels[position] > 4:
            raise invalid
        position += row


# Parameter schemas.

_SCHEMA_KEYWORDS = ("type", "title", "properties", "required", "additionalProperties")
_RULE_KEYWORDS = ("type", "title", "description", "enum", "minimum", "maximum", "maxLength")


def _members(value: object) -> dict[str, object]:
    if not isinstance(value, dict):
        _fail("Expected a JSON object.")
    return value


def _keywords(rules: dict[str, object], allowed: tuple[str, ...]) -> None:
    unsupported = sorted(set(rules) - set(allowed))
    if unsupported:
        _fail(
            f"Unsupported schema keyword in the tool parameters. Supported: {', '.join(allowed)}."
        )


def _title(rules: dict[str, object]) -> None:
    if "title" not in rules:
        return
    title = rules["title"]
    message = "A parameter title must be 1 to 80 characters of text without line breaks."
    if not isinstance(title, str) or any(
        unicodedata.category(character) in ("Cc", "Zl", "Zp") for character in title
    ):
        _fail(message)
    if not 1 <= len(title.strip()) <= 80:
        _fail(message)
    _reject_format(title)


def _numeric(token: str) -> decimal.Decimal | float:
    try:
        return decimal.Decimal(token)
    except decimal.InvalidOperation:
        return _read_double(token)


def _compare(left: str, right: str) -> int:
    first, second = _numeric(left), _numeric(right)
    if isinstance(first, float) or isinstance(second, float):
        first, second = float(first), float(second)
    return (first > second) - (first < second)


def _kind(value: object) -> str:
    if isinstance(value, bool):
        return "boolean"
    if isinstance(value, _Number):
        return "number"
    if isinstance(value, str):
        return "string"
    if isinstance(value, list):
        return "array"
    return "object"


def _validate_value(name: str, value: object, rules: dict[str, object], check_enum: bool) -> object:
    kind = rules["type"]
    if kind == "string" and isinstance(value, str):
        typed: object = value
    elif kind == "boolean" and isinstance(value, bool):
        typed = value
    elif kind in ("number", "integer") and isinstance(value, _Number):
        number = _read_double(value.text)
        if kind == "integer":
            if number != math.trunc(number):
                _fail(f"args.{name}: expected integer.")
            integer = _numeric(value.text)
            if (
                isinstance(integer, float)
                or integer != integer.to_integral_value()
                or not _INT64_MIN <= integer <= _INT64_MAX
            ):
                _fail(f"args.{name}: integer must fit Int64.")
            typed = int(integer)
        else:
            typed = number
        minimum, maximum = rules.get("minimum"), rules.get("maximum")
        if isinstance(minimum, _Number) and _compare(value.text, minimum.text) < 0:
            _fail(f"args.{name}: below minimum.")
        if isinstance(maximum, _Number) and _compare(value.text, maximum.text) > 0:
            _fail(f"args.{name}: above maximum.")
    else:
        _fail(f"args.{name}: expected {kind}.")
    limit = rules.get("maxLength")
    if isinstance(typed, str) and isinstance(limit, _Number) and len(typed) > float(limit.text):
        _fail(f"args.{name}: exceeds maxLength.")
    enumeration = rules.get("enum")
    if check_enum and isinstance(enumeration, list):
        for item in enumeration:
            if _kind(item) != _kind(value):
                continue
            if isinstance(value, _Number):
                same = _compare(item.text, value.text) == 0
            else:
                same = item == value
            if same:
                return typed
        _fail(f"args.{name}: value is not in enum.")
    return typed


def _validate_schema(schema: dict[str, object]) -> None:
    """Port of ToolArguments.ValidateSchema with title line separators rejected."""
    _keywords(schema, _SCHEMA_KEYWORDS)
    _title(schema)
    if schema.get("type") != "object":
        _fail("parameters.type must be object.")
    if "additionalProperties" in schema and schema["additionalProperties"] is not False:
        _fail("additionalProperties must be false.")
    properties = _members(schema["properties"]) if "properties" in schema else {}
    for key, node in properties.items():
        _reject_format(key)
        rules = _members(node)
        _keywords(rules, _RULE_KEYWORDS)
        _title(rules)
        primitive = rules.get("type")
        if primitive not in ("string", "number", "integer", "boolean"):
            _fail(f"parameters.{key}: type must be string, number, integer or boolean.")
        if "description" in rules and not isinstance(rules["description"], str):
            _fail(f"parameters.{key}.description must be text.")
        for bound in ("minimum", "maximum", "maxLength"):
            if bound not in rules:
                continue
            value = rules[bound]
            if not isinstance(value, _Number):
                _fail(f"parameters.{key}.{bound} is invalid for its type.")
            number = _read_double(value.text)
            if (
                primitive != "string" or number < 0 or number != math.trunc(number)
                if bound == "maxLength"
                else primitive not in ("number", "integer")
            ):
                _fail(f"parameters.{key}.{bound} is invalid for its type.")
        minimum, maximum = rules.get("minimum"), rules.get("maximum")
        if (
            isinstance(minimum, _Number)
            and isinstance(maximum, _Number)
            and _compare(minimum.text, maximum.text) > 0
        ):
            _fail(f"parameters.{key}: minimum exceeds maximum.")
        if "enum" in rules:
            enumeration = rules["enum"]
            if not isinstance(enumeration, list) or not enumeration:
                _fail(f"parameters.{key}.enum must be a nonempty array.")
            for item in enumeration:
                _validate_value(key, item, rules, False)
    if "required" in schema:
        required = schema["required"]
        if (
            not isinstance(required, list)
            or any(not isinstance(item, str) or item not in properties for item in required)
            or len(set(required)) != len(required)
        ):
            _fail("required must contain distinct declared parameter names.")


def _normalize_schema_value(value: object) -> object:
    if isinstance(value, str):
        return _normalize_text(value)
    if isinstance(value, list):
        return [_normalize_schema_value(item) for item in value]
    if isinstance(value, dict):
        result: dict[str, object] = {}
        for key, item in value.items():
            name = _normalize_text(key)
            if name in result:
                _fail("Tool parameters contain duplicate properties.")
            result[name] = _normalize_schema_value(item)
        return result
    return value


def _integer_scalar(value: object) -> int:
    if isinstance(value, _Number) and (exact := _exact_integer(value.text)) is not None:
        return exact
    _fail("Integer form and schema values must fit Int64 exactly.")


def _number_scalar(value: object) -> float:
    if isinstance(value, _Number):
        return _read_double(value.text)
    _fail("Numeric form values must be finite JSON numbers.")


def _scalar(value: object) -> object:
    if isinstance(value, str):
        return _normalize_text(value)
    if isinstance(value, bool):
        return value
    if isinstance(value, _Number):
        exact = _exact_integer(value.text)
        return exact if exact is not None else _read_double(value.text)
    _fail("Form values must be finite JSON scalars.")


def _normalize_schema(schema: str) -> tuple[str, dict[str, object]]:
    if len(schema.encode("utf-8", "surrogatepass")) > 65536:
        _fail("Parameters exceed 64 KB.")
    original = _parse(schema, 8)
    root = _fields(
        _normalize_schema_value(original),
        ("type",),
        "title",
        "properties",
        "required",
        "additionalProperties",
    )
    try:
        _validate_schema(_members(original))
    except PackFileError as error:
        raise PackFileError(
            f"Tool parameters do not match the closed scalar schema. {error}"
        ) from error
    properties = root["properties"] if isinstance(root.get("properties"), dict) else {}
    for rules in properties.values():
        if not isinstance(rules, dict) or rules.get("type") != "integer":
            continue
        for bound in ("minimum", "maximum"):
            number = rules.get(bound)
            if not isinstance(number, _Number):
                continue
            exact = _exact_integer(number.text)
            if exact is not None:
                rules[bound] = exact
                continue
            try:
                value = decimal.Decimal(number.text)
            except decimal.InvalidOperation:
                _fail("Integer schema bounds must fit Int64.")
            if not _INT64_MIN <= value <= _INT64_MAX or value == value.to_integral_value():
                _fail("Integer schema bounds must fit Int64.")
        if isinstance(rules.get("enum"), list):
            rules["enum"] = [_integer_scalar(item) for item in rules["enum"]]
    parameters = _write(root)
    if len(parameters.encode("utf-8")) > 65536:
        _fail("Canonical parameters exceed 64 KB.")
    try:
        _validate_schema(_members(_parse(parameters, 8)))
    except PackFileError as error:
        raise PackFileError(
            f"Tool parameters do not match the closed scalar schema. {error}"
        ) from error
    return parameters, properties


# Form blocks.

_BLOCK_OPTIONAL = (
    "extensions",
    "direction",
    "required",
    "file",
    "columns",
    "sheet",
    "uniqueKey",
    "category",
    "choices",
    "default",
)


def _read_block(value: object) -> dict[str, object]:
    fields = _fields(value, ("kind", "name", "label"), *_BLOCK_OPTIONAL)
    for name in ("kind", "name", "label", "direction", "file", "sheet", "uniqueKey", "category"):
        _optional(fields, name, str)
    _optional(fields, "required", bool)
    extensions = _optional(fields, "extensions", list)
    if extensions is not None and not all(isinstance(item, str) for item in extensions):
        _fail("File extensions must be strings.")
    columns = _optional(fields, "columns", list)
    if columns is not None:
        for column in columns:
            entry = _fields(column, ("name", "type", "required"))
            _string(entry, "name")
            _string(entry, "type")
            _optional(entry, "required", bool)
    _optional(fields, "choices", list)
    return dict(fields)


def _normalize_block(block: dict[str, object], properties: dict[str, object]) -> dict[str, object]:
    choices = block.get("choices")
    if isinstance(choices, list) and len(choices) > 32:
        _fail("An options block can declare at most 32 choices.")
    rules = properties.get(str(block["name"])) if block["kind"] == "options" else None
    kind = rules.get("type") if isinstance(rules, dict) else None
    convert = (
        _integer_scalar if kind == "integer" else _number_scalar if kind == "number" else _scalar
    )
    result = dict(block)
    if choices is not None:
        result["choices"] = [convert(item) for item in choices]
    if "default" in block:
        result["default"] = convert(block["default"])
    return result


def _validate_forms(blocks: list[dict[str, object]], mode: str, scalar_names: set[str]) -> None:
    if len(blocks) > 32:
        _fail("A tool form can contain at most 32 blocks.")
    declared: dict[str, dict[str, object]] = {}
    managed_inputs = has_preview = False
    for block in blocks:
        name = _text(block["name"], 100)
        _text(block["label"], 160)
        if name in declared:
            _fail("Tool form names must be unique.")
        declared[name] = block
        kind = block["kind"]
        is_file = any(key in block for key in ("extensions", "direction", "required"))
        is_table = any(key in block for key in ("file", "sheet", "columns", "uniqueKey"))
        is_options = "choices" in block or "default" in block
        if (
            (is_file and kind != "file")
            or (is_table and kind != "table")
            or (is_options and kind != "options")
            or ("category" in block and kind != "elements")
        ):
            _fail("Tool form block contains fields for another kind.")
        if (name in scalar_names) != (kind == "options"):
            _fail(
                "Only options blocks can bind to scalar parameters, "
                "and they must name a declared parameter."
            )
        if kind == "file":
            extensions = block.get("extensions")
            if (
                block.get("direction") not in ("in", "out")
                or not isinstance(extensions, list)
                or not 0 < len(extensions) <= 2
                or any(item not in (".csv", ".xlsx") for item in extensions)
                or len(set(extensions)) != len(extensions)
                or (block["direction"] == "in") != ("required" in block)
            ):
                _fail(
                    "The file block needs a direction, allowed formats, and an input required flag."
                )
            managed_inputs |= block["direction"] == "in"
        elif kind == "elements":
            if "category" in block:
                _text(block["category"], 160)
            managed_inputs = True
        elif kind == "options":
            choices = block.get("choices")
            if isinstance(choices, list):
                if not 0 < len(choices) <= 32:
                    _fail("An options block can declare 1 to 32 choices.")
                for choice in choices:
                    _validate_form_scalar(choice)
            if "default" in block:
                _validate_form_scalar(block["default"])
        elif kind == "table":
            _validate_table(block)
        elif kind == "preview":
            if has_preview:
                _fail("A tool form can contain only one preview.")
            has_preview = True
        else:
            _fail("Unknown tool form block kind.")
    bound_files: set[str] = set()
    for block in blocks:
        if block["kind"] != "table":
            continue
        source = declared.get(str(block["file"]))
        if source is None or source["kind"] != "file" or source.get("direction") != "in":
            _fail("A table must link to a declared input file.")
        if source["name"] in bound_files:
            _fail("An input file can have only one table declaration.")
        bound_files.add(str(source["name"]))
        if "sheet" in block and ".xlsx" not in source["extensions"]:
            _fail("A named sheet requires an XLSX input.")
    if mode == "action" and managed_inputs and not has_preview:
        _fail("An action with managed inputs requires a preview.")


def _validate_form_scalar(value: object) -> None:
    if isinstance(value, str):
        _reject_format(value)
    elif isinstance(value, float):
        if math.isnan(value) or math.isinf(value):
            _fail("Options must contain JSON scalar values.")
    elif not isinstance(value, int):
        _fail("Options must contain JSON scalar values.")


def _validate_table(block: dict[str, object]) -> None:
    _text(block.get("file"), 100)
    if "sheet" in block:
        _text(block["sheet"], 31)
    columns = block.get("columns")
    if not isinstance(columns, list) or not 0 < len(columns) <= 200:
        _fail("A table must declare 1 to 200 columns.")
    names: set[str] = set()
    for column in columns:
        name = _text(column["name"], 160)
        if name in names:
            _fail("Table column names must be unique.")
        names.add(name)
        if column["type"] not in ("text", "number", "integer", "boolean"):
            _fail("Unknown table column type.")
    if "uniqueKey" in block and block["uniqueKey"] not in names:
        _fail("A table unique key must name a declared column.")


def _validate_options(block: dict[str, object], rules: object) -> None:
    schema = _write({"type": "object", "properties": {block["name"]: rules}})
    parsed = _members(_parse(schema, 8))
    _validate_schema(parsed)
    rule_set = _members(_members(parsed["properties"])[str(block["name"])])

    def check(value: object) -> tuple[str, object]:
        text = _write(value)
        argument = _parse(text, 12)
        if not isinstance(argument, (str, bool, _Number)):
            _fail("A form choice or default violates its scalar parameter schema.")
        try:
            typed = _validate_value(str(block["name"]), argument, rule_set, True)
        except PackFileError as error:
            raise PackFileError(
                "A form choice or default violates its scalar parameter schema."
            ) from error
        return type(typed).__name__, typed

    choices = block.get("choices")
    seen: set[tuple[str, object]] = set()
    for choice in choices or []:
        checked = check(choice)
        if checked in seen:
            _fail("Form choices must be distinct.")
        seen.add(checked)
    if "default" in block and check(block["default"]) not in seen and choices is not None:
        _fail("The options default must be one of the declared choices.")


def _block_object(block: dict[str, object]) -> dict[str, object]:
    result = {
        key: block[key]
        for key in (
            "kind",
            "name",
            "label",
            "direction",
            "extensions",
            "required",
            "file",
            "sheet",
            "uniqueKey",
            "category",
            "choices",
            "default",
        )
        if key in block
    }
    if "columns" in block:
        result["columns"] = [
            {key: column[key] for key in ("name", "type", "required") if key in column}
            for column in block["columns"]
        ]
    return result


# Members and the pack.


def _validate_tests(text: str) -> None:
    """Check the shape of stored test cases; revit_test_tool owns their meaning."""
    if len(text.encode("utf-8", "surrogatepass")) > 65536:
        _fail("Test cases exceed 64 KB.")
    cases = _parse(text, 16)
    if not isinstance(cases, list) or not 1 <= len(cases) <= 50:
        _fail("tests must contain 1 to 50 cases.")
    names = [case.get("name") if isinstance(case, dict) else None for case in cases]
    if any(not isinstance(name, str) or not name.strip() for name in names):
        _fail("Every test case must be a JSON object with a name.")
    if len(set(names)) != len(names):
        _fail("Test case names must be distinct.")

    def check(value: object) -> None:
        if isinstance(value, str):
            _display_text(value)
        elif isinstance(value, dict):
            for key, item in value.items():
                _display_text(key)
                check(item)
        elif isinstance(value, list):
            for item in value:
                check(item)

    check(cases)


def _seal_member(value: object) -> dict[str, object]:
    fields = _fields(
        value,
        (
            "format",
            "formatVersion",
            "name",
            "label",
            "description",
            "mode",
            "testedRevitYears",
            "transaction",
            "parameters",
            "code",
            "fingerprint",
        ),
        "form",
        "icon16",
        "icon32",
        "tests",
    )
    blocks = _optional(fields, "form", list)
    if blocks is not None and len(blocks) > 32:
        _fail("A tool form can contain at most 32 blocks.")
    forms = [_read_block(block) for block in blocks] if blocks is not None else None
    for key in ("format", "name", "label", "description", "mode", "transaction"):
        _string(fields, key)
    parameters_text, code_text, supplied = (
        _string(fields, key) for key in ("parameters", "code", "fingerprint")
    )
    years = _integers(fields, "testedRevitYears")
    version = _integer(fields["formatVersion"])
    icon16, icon32 = _optional(fields, "icon16", str), _optional(fields, "icon32", str)
    if fields["format"] != PACK_MEMBER_FORMAT or version != PACK_FORMAT_VERSION:
        _fail("Invalid managed tool format or version.")
    name = str(fields["name"])
    if not _TOOL_NAME.fullmatch(name) or _RESERVED_NAME.fullmatch(name):
        _fail("A tool name must match ^[a-z][a-z0-9_]{2,47}$ and not be a reserved device name.")
    _text(fields["label"], 80)
    _text(fields["description"], 4000, multiline=True)
    mode, transaction = str(fields["mode"]), str(fields["transaction"])
    if mode not in ("read", "action"):
        _fail("Mode must be read or action.")
    if transaction not in ("auto", "group"):
        _fail("Transaction mode must be auto or group.")
    previous = 2021
    for year in years:
        if year <= previous or year > 2027:
            _fail("testedRevitYears must contain distinct ascending supported years.")
        previous = year
    _display_text(code_text)
    if not code_text.strip() or len(code_text.encode("utf-8")) > _MAX_SOURCE_BYTES:
        _fail("Source must contain 1 to 256 KB of UTF-8 text.")
    code = code_text.replace("\r\n", "\n").replace("\r", "\n").strip() + "\n"
    if len(code.encode("utf-8")) > _MAX_SOURCE_BYTES:
        _fail("Normalized source exceeds 256 KB.")
    parameters, properties = _normalize_schema(parameters_text)
    form = None
    if forms is not None:
        form = [_normalize_block(block, properties) for block in forms]
        _validate_forms(form, mode, set(properties))
        for block in form:
            if block["kind"] == "options":
                _validate_options(block, properties[str(block["name"])])
    for icon, size in ((icon16, 16), (icon32, 32)):
        if icon is not None:
            _validate_png(icon, size)
    tests = _optional(fields, "tests", str)
    if tests is not None:
        _validate_tests(tests)
    member: dict[str, object] = {
        "format": PACK_MEMBER_FORMAT,
        "formatVersion": PACK_FORMAT_VERSION,
        "name": name,
        "label": fields["label"],
        "description": _normalize_text(fields["description"]),
        "mode": mode,
        "testedRevitYears": years,
        "transaction": transaction,
        "parameters": parameters,
        "code": code,
    }
    if form is not None:
        member["form"] = [_block_object(block) for block in form]
    if icon16 is not None:
        member["icon16"] = icon16
    if icon32 is not None:
        member["icon32"] = icon32
    if tests is not None:
        member["tests"] = tests
    fingerprint = _fingerprint(member)
    if supplied != fingerprint:
        _fail("The file does not match its fingerprint and should be exported again.")
    return member


def _validate_source(value: object) -> dict[str, str]:
    fields = _fields(value, ("repository", "path", "commit"))
    repository, path, commit = (_string(fields, key) for key in ("repository", "path", "commit"))
    _https_url(repository)
    _text(path, 512)
    if path.startswith("/") or ".." in path.replace("\\", "/").split("/"):
        _fail("Pack source path must be relative and without '..' segments.")
    if not _COMMIT.fullmatch(commit):
        _fail("Pack source commit must be 40 lowercase hexadecimal characters.")
    return {"repository": repository, "path": path, "commit": commit}


def _seal_manifest(value: object) -> dict[str, object]:
    fields = _fields(
        value,
        ("id", "name", "version", "publisher", "description", "minProductVersion", "revitYears"),
        "publisherUrl",
        "homepage",
        "support",
        "licence",
        "aiInstruction",
        "capabilities",
        "source",
        "icon16",
        "icon32",
    )
    for key in ("id", "name", "version", "publisher", "description", "minProductVersion"):
        _string(fields, key)
    years = _integers(fields, "revitYears")
    optional = {
        key: _optional(fields, key, str)
        for key in (
            "publisherUrl",
            "homepage",
            "support",
            "licence",
            "aiInstruction",
            "icon16",
            "icon32",
        )
    }
    capabilities = _optional(fields, "capabilities", list)
    pack_id = str(fields["id"])
    if not 3 <= len(pack_id) <= 80 or not _PACK_ID.fullmatch(pack_id):
        _fail("Pack id must use the lowercase publisher.pack-name format.")
    _version(str(fields["version"]))
    _version(str(fields["minProductVersion"]))
    _text(fields["name"], 160)
    _text(fields["publisher"], 160)
    _text(fields["description"], 4000, multiline=True)
    for key in ("publisherUrl", "homepage", "support"):
        if optional[key] is not None:
            _https_url(optional[key])
    if optional["licence"] is not None:
        _text(optional["licence"], 160)
    previous = 999
    for year in years:
        if year <= previous or year > 9999:
            _fail("Pack revitYears must contain ascending, distinct four-digit years.")
        previous = year
    instruction = optional["aiInstruction"]
    if instruction is not None:
        _text(instruction, 512, multiline=True)
        if sum(1 for c in instruction.replace("\r\n", "\n") if c in "\r\n") >= 8:
            _fail("Pack AI instructions can contain at most eight lines.")
    if capabilities is not None and (
        not 1 <= len(capabilities) <= 4
        or any(item not in PACK_CAPABILITIES for item in capabilities)
        or len(set(capabilities)) != len(capabilities)
    ):
        _fail(
            "Pack capabilities must be a distinct, non-empty list of "
            "read, action, file-io or csharp-code."
        )
    source = _validate_source(fields["source"]) if "source" in fields else None
    for key, size in (("icon16", 16), ("icon32", 32)):
        if optional[key] is not None:
            _validate_png(optional[key], size)
    pack: dict[str, object] = {
        key: fields[key] for key in ("id", "name", "version", "publisher", "minProductVersion")
    }
    pack["description"] = _normalize_text(fields["description"])
    pack["revitYears"] = years
    for key in ("publisherUrl", "homepage", "support", "licence"):
        if optional[key] is not None:
            pack[key] = optional[key]
    if instruction is not None:
        pack["aiInstruction"] = _normalize_text(instruction)
    if capabilities is not None:
        pack["capabilities"] = list(capabilities)
    if source is not None:
        pack["source"] = source
    for key in ("icon16", "icon32"):
        if optional[key] is not None:
            pack[key] = optional[key]
    return pack


def validate_pack_file(data: bytes) -> PackSummary:
    """Validate a .mcptools.json pack and recompute its fingerprints.

    Raises PackFileError with a user-facing message when the file is invalid or forged.
    """
    if len(data) > PACK_MAX_BYTES:
        _fail("Tool file exceeds 16 MB.")
    start = 3 if data[:3] == b"\xef\xbb\xbf" else 0
    try:
        text = data[start:].decode("utf-8")
    except UnicodeDecodeError:
        _fail("Tool file must contain valid UTF-8.")
    root = _fields(_parse(text), ("format", "formatVersion", "pack", "tools", "fingerprint"))
    if (
        root["format"] != PACK_FORMAT
        or not isinstance(root["formatVersion"], _Number)
        or _integer(root["formatVersion"]) != PACK_FORMAT_VERSION
    ):
        _fail(
            "Install pack requires a managed v2 tool pack. "
            "Review and re-export named prototype drafts as v2."
        )
    tools = root["tools"]
    if not isinstance(tools, list) or not 1 <= len(tools) <= PACK_MAX_TOOLS:
        _fail("A tool pack must contain 1 to 100 tools.")
    pack = _seal_manifest(root["pack"])
    members = [_seal_member(member) for member in tools]
    if len({member["name"] for member in members}) != len(members):
        _fail("Duplicate tool name in the file.")
    fingerprint = _fingerprint(
        {
            "format": PACK_FORMAT,
            "formatVersion": PACK_FORMAT_VERSION,
            "pack": pack,
            "tools": [_fingerprint(member) for member in members],
        }
    )
    if root["fingerprint"] != fingerprint:
        _fail("The file does not match its fingerprint and should be exported again.")
    return PackSummary(
        id=str(pack["id"]),
        version=str(pack["version"]),
        name=str(pack["name"]),
        capabilities=tuple(pack.get("capabilities", ())),
        tool_count=len(members),
        fingerprint=fingerprint,
    )


def compare_versions(left: str, right: str) -> int:
    """SemVer 2 precedence: negative when left is older, 0 when equal, positive when newer."""
    _version(left)
    _version(right)

    def split(value: str) -> tuple[list[int], list[str] | None]:
        core, _, rest = value.partition("+")[0].partition("-")
        return [int(part) for part in core.split(".")], rest.split(".") if rest else None

    left_core, left_pre = split(left)
    right_core, right_pre = split(right)
    if left_core != right_core:
        return -1 if left_core < right_core else 1
    if left_pre is None or right_pre is None:
        return (right_pre is None) - (left_pre is None) if left_pre != right_pre else 0
    for first, second in zip(left_pre, right_pre, strict=False):
        first_numeric, second_numeric = first.isdigit(), second.isdigit()
        if first_numeric != second_numeric:
            return -1 if first_numeric else 1
        if first_numeric:
            if int(first) != int(second):
                return -1 if int(first) < int(second) else 1
        elif first != second:
            return -1 if first < second else 1
    return (len(left_pre) > len(right_pre)) - (len(left_pre) < len(right_pre))


def check_pack_metadata(
    *,
    pack_id: str,
    name: str,
    version: str,
    publisher: str,
    description: str,
    min_product_version: str,
    revit_years: list[int],
    capabilities: list[str],
) -> None:
    """Apply the manifest rules for the fields a catalog entry repeats. Raises PackFileError."""
    if not 3 <= len(pack_id) <= 80 or not _PACK_ID.fullmatch(pack_id):
        _fail("Pack id must use the lowercase publisher.pack-name format.")
    _version(version)
    _version(min_product_version)
    _text(name, 160)
    _text(publisher, 160)
    _text(description, 4000, multiline=True)
    previous = 999
    for year in revit_years:
        if year <= previous or year > 9999:
            _fail("Pack revitYears must contain ascending, distinct four-digit years.")
        previous = year
    if (
        not 1 <= len(capabilities) <= 4
        or any(item not in PACK_CAPABILITIES for item in capabilities)
        or len(set(capabilities)) != len(capabilities)
    ):
        _fail(
            "Pack capabilities must be a distinct, non-empty list of "
            "read, action, file-io or csharp-code."
        )
