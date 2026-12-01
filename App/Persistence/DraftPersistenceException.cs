#nullable enable

using System;

namespace LMUPowerPack.Persistence;

/// <summary>Class of failure reported by <see cref="DraftPersistenceException"/>.</summary>
public enum DraftPersistenceError
{
    /// <summary>The snapshot file's schema version is not one this app understands.</summary>
    UnknownSchemaVersion,

    /// <summary>
    /// The snapshot file is malformed or structurally invalid (duplicate ids, dangling selection,
    /// out-of-range or unsupported field values).
    /// </summary>
    CorruptFile,

    /// <summary>
    /// An API argument was invalid (empty/oversized name, AI outside 75..100, unknown career id).
    /// No file was written.
    /// </summary>
    InvalidInput,

    /// <summary>The cross-process writer lock could not be acquired within the timeout.</summary>
    LockTimeout,

    /// <summary>A write could not be durably committed; the previous snapshot remains intact.</summary>
    WriteFailed,
}

/// <summary>
/// Raised when a draft snapshot operation cannot be completed.
///
/// Callers must treat <see cref="DraftPersistenceError.CorruptFile"/> and
/// <see cref="DraftPersistenceError.UnknownSchemaVersion"/> as "do not reset, do not overwrite":
/// surface the condition to the user and preserve the file on disk.
/// </summary>
public sealed class DraftPersistenceException : Exception
{
    public DraftPersistenceError Error { get; }

    public DraftPersistenceException(DraftPersistenceError error, string message)
        : base(message) => Error = error;

    public DraftPersistenceException(DraftPersistenceError error, string message, Exception inner)
        : base(message, inner) => Error = error;
}
