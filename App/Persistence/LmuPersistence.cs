#nullable enable

using System;

namespace LMUPowerPack.Persistence;

/// <summary>Class of failure reported by the LMU automation persistence stores.</summary>
public enum LmuPersistenceError
{
    /// <summary>A file's schema version is not one this app understands.</summary>
    UnknownSchemaVersion,

    /// <summary>A file is malformed or structurally invalid. Never silently reset or overwrite.</summary>
    CorruptFile,

    /// <summary>An API argument was invalid. No file was written.</summary>
    InvalidInput,

    /// <summary>The cross-process writer lock could not be acquired within the timeout.</summary>
    LockTimeout,

    /// <summary>A write could not be durably committed; the previous snapshot remains intact.</summary>
    WriteFailed,

    /// <summary>Evidence bytes were missing, changed, or no longer reparseable — fail closed.</summary>
    EvidenceMismatch,
}

/// <summary>
/// Raised when an LMU persistence operation cannot be completed. Callers must treat
/// <see cref="LmuPersistenceError.CorruptFile"/> and <see cref="LmuPersistenceError.UnknownSchemaVersion"/>
/// as "do not reset, do not overwrite": surface the condition and preserve the file on disk.
/// </summary>
public sealed class LmuPersistenceException : Exception
{
    public LmuPersistenceError Error { get; }

    public LmuPersistenceException(LmuPersistenceError error, string message)
        : base(message) => Error = error;

    public LmuPersistenceException(LmuPersistenceError error, string message, Exception inner)
        : base(message, inner) => Error = error;
}
