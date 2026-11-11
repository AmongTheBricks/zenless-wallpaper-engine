"""Exception hierarchy for sr6k.

Every error renders as ``message`` plus zero or more remediation ``hints``.
The CLI never prints a traceback for these (unless ``--debug`` is used).
"""

from __future__ import annotations


class Sr6kError(Exception):
    """Base class for all sr6k errors."""

    def __init__(self, message: str, hints: list[str] | None = None) -> None:
        super().__init__(message)
        self.message = str(message)
        self.hints = list(hints or [])

    def render(self) -> str:
        lines = [self.message]
        for hint in self.hints:
            lines.append(f"  hint: {hint}")
        return "\n".join(lines)

    def __str__(self) -> str:  # pragma: no cover - trivial
        return self.render()


class Sr6kConfigError(Sr6kError):
    """Bad CLI usage, bad configuration, or an impossible geometry request."""


class Sr6kEnvError(Sr6kError):
    """A required runtime dependency / backend / model is unavailable."""


class Sr6kJobError(Sr6kError):
    """A single source/output job failed (I/O, degenerate image, size guard)."""
