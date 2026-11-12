"""Shared constants for the asset-dump importer."""

PREFIX = "Mindscape_"
REPORT_NAME = "_parse_report.json"
COUNT_KEYS: tuple[str, ...] = (
    "copied",
    "skipped_identical",
    "overwritten",
    "unmapped",
    "ignored",
    "duplicate",
    "conflict",
    "error",
    "backgrounds",
)
