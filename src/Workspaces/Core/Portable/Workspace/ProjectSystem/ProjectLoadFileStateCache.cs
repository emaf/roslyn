// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using Roslyn.Utilities;

namespace Microsoft.CodeAnalysis.ProjectSystem;

/// <summary>
/// Caches reference file state (timestamp, length) and assembly MVIDs for the duration of a single project load.
/// Loading many projects re-checks the same framework, package, and analyzer files once per project; within one load
/// those files are expected to be stable, so each is checked once. The cache exists only while a load scope is active
/// (plus a short linger so sequentially applied projects share it) and is discarded afterwards, so a later load always
/// re-reads from disk. Only code running in the asynchronous flow of a load scope uses the cache; everything else,
/// including work that runs concurrently with a load, passes straight through to the file system.
/// </summary>
internal static class ProjectLoadFileStateCache
{
    /// <summary>
    /// Project system clients commonly apply the projects of one load one after another, so the active scope count
    /// briefly drops to zero between projects. Keep the cache for this long after the last scope ends.
    /// </summary>
    internal static TimeSpan LingerTime = TimeSpan.FromSeconds(1);

    internal static int MaxEntries = 16 * 1024;

    private static readonly object s_gate = new();
    private static readonly Timer s_discardTimer = new(static _ => DiscardIfIdle(), state: null, Timeout.Infinite, Timeout.Infinite);
    private static readonly AsyncLocal<bool> s_inLoadScope = new();
    private static int s_activeScopes;
    private static volatile LoadSession? s_session;

    internal static bool HasSession => s_session is not null;

    /// <summary>
    /// Starts (or joins) a project load. Reference file checks made from the current asynchronous flow until the result
    /// is disposed use the load's cache. Dispose the result when this part of the load is complete.
    /// </summary>
    public static IDisposable BeginLoadScope()
    {
        var wasInLoadScope = s_inLoadScope.Value;
        s_inLoadScope.Value = true;
        StartScope();
        return new Scope(wasInLoadScope);
    }

    /// <summary>
    /// Keeps the current load's cache alive (for example across a batch spanning several requests) without making the
    /// current asynchronous flow use it. Callers that read files must still use <see cref="BeginLoadScope"/>.
    /// </summary>
    public static IDisposable KeepLoadAlive()
    {
        StartScope();
        return new Scope(wasInLoadScope: null);
    }

    private static void StartScope()
    {
        lock (s_gate)
        {
            s_activeScopes++;
            s_session ??= new LoadSession();
            s_discardTimer.Change(Timeout.Infinite, Timeout.Infinite);
        }
    }

    private static LoadSession? CurrentSession => s_inLoadScope.Value ? s_session : null;

    /// <summary>
    /// Drops everything cached for the current load. Called when a watched reference file changes.
    /// </summary>
    public static void Invalidate()
    {
        lock (s_gate)
        {
            // Replace rather than clear, so a read that started before the change cannot repopulate the new session.
            if (s_session is not null)
                s_session = new LoadSession();
        }
    }

    /// <summary>
    /// Equivalent to <see cref="FileUtilities.GetFileTimeStamp(string)"/>, cached for the current load.
    /// </summary>
    public static DateTime GetFileTimeStamp(string fullPath)
    {
        var session = CurrentSession;
        if (session is null)
            return FileUtilities.GetFileTimeStamp(fullPath);

        return session.GetFileState(fullPath).TimeStamp;
    }

    /// <summary>
    /// Returns the MVID of the assembly at <paramref name="fullPath"/>, cached for the current load and keyed by the
    /// file's timestamp and length. Failures are never cached.
    /// </summary>
    public static Guid ReadMvid(string fullPath)
    {
        var session = CurrentSession;
        if (session is null)
            return AssemblyUtilities.ReadMvid(fullPath);

        FileState state;
        try
        {
            state = session.GetFileState(fullPath);
        }
        catch (IOException)
        {
            return AssemblyUtilities.ReadMvid(fullPath);
        }

        if (session.Mvids.TryGetValue(fullPath, out var cached) && cached.State == state)
            return cached.Mvid;

        var mvid = AssemblyUtilities.ReadMvid(fullPath);
        if (state.Length >= 0)
            session.TryAdd(session.Mvids, fullPath, (state, mvid));

        return mvid;
    }

    private static void EndScope()
    {
        lock (s_gate)
        {
            Contract.ThrowIfFalse(s_activeScopes > 0);
            if (--s_activeScopes == 0)
            {
                if (LingerTime <= TimeSpan.Zero)
                    s_session = null;
                else
                    s_discardTimer.Change(LingerTime, Timeout.InfiniteTimeSpan);
            }
        }
    }

    private static void DiscardIfIdle()
    {
        lock (s_gate)
        {
            if (s_activeScopes == 0)
                s_session = null;
        }
    }

    private readonly record struct FileState(DateTime TimeStamp, long Length);

    private sealed class LoadSession
    {
        private int _entryCount;

        public readonly ConcurrentDictionary<string, FileState> FileStates = new(StringComparer.Ordinal);
        public readonly ConcurrentDictionary<string, (FileState State, Guid Mvid)> Mvids = new(StringComparer.Ordinal);

        public FileState GetFileState(string fullPath)
        {
            if (FileStates.TryGetValue(fullPath, out var state))
                return state;

            // Same timestamp semantics as FileUtilities.GetFileTimeStamp: a missing file yields the default file time,
            // and other failures surface as IOException. Failures are not cached.
            var timeStamp = FileUtilities.GetFileTimeStamp(fullPath);
            long length;
            try
            {
                var info = new FileInfo(fullPath);
                length = info.Exists ? info.Length : -1;
            }
            catch (Exception e) when (e is not IOException)
            {
                throw new IOException(e.Message, e);
            }

            state = new FileState(timeStamp, length);
            TryAdd(FileStates, fullPath, state);
            return state;
        }

        public void TryAdd<TValue>(ConcurrentDictionary<string, TValue> dictionary, string key, TValue value)
        {
            if (Volatile.Read(ref _entryCount) >= MaxEntries)
                return;

            if (dictionary.TryAdd(key, value))
                Interlocked.Increment(ref _entryCount);
            else
                dictionary[key] = value;
        }
    }

    private sealed class Scope(bool? wasInLoadScope) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                if (wasInLoadScope is { } value)
                    s_inLoadScope.Value = value;
                EndScope();
            }
        }
    }
}
