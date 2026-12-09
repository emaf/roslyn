// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis.ProjectSystem;
using Microsoft.CodeAnalysis.Test.Utilities;
using Roslyn.Test.Utilities;
using Roslyn.Utilities;
using Xunit;

namespace Microsoft.CodeAnalysis.UnitTests;

public sealed class ProjectLoadFileStateCacheTests : TestBase
{
    private static readonly DateTime s_time1 = new(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime s_time2 = new(2021, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static readonly string s_assembly1 = typeof(object).Assembly.Location;
    private static readonly string s_assembly2 = typeof(Enumerable).Assembly.Location;

    public ProjectLoadFileStateCacheTests()
    {
        ProjectLoadFileStateCache.LingerTime = TimeSpan.Zero;
        Assert.False(ProjectLoadFileStateCache.HasSession);
    }

    public override void Dispose()
    {
        ProjectLoadFileStateCache.LingerTime = TimeSpan.FromSeconds(1);
        ProjectLoadFileStateCache.MaxEntries = 16 * 1024;
        base.Dispose();
    }

    private string CreateFile(DateTime timeStamp, string? copyFrom = null)
    {
        var file = Temp.CreateFile();
        if (copyFrom != null)
            file.CopyContentFrom(copyFrom);
        else
            file.WriteAllText("a");

        File.SetLastWriteTimeUtc(file.Path, timeStamp);
        return file.Path;
    }

    private static void Replace(string path, DateTime timeStamp, string? copyFrom = null)
    {
        if (copyFrom != null)
            File.Copy(copyFrom, path, overwrite: true);
        else
            File.WriteAllText(path, "bb");

        File.SetLastWriteTimeUtc(path, timeStamp);
    }

    [Fact]
    public void WithoutScope_ReadsFileSystemEveryTime()
    {
        var path = CreateFile(s_time1);
        Assert.Equal(s_time1, ProjectLoadFileStateCache.GetFileTimeStamp(path));

        Replace(path, s_time2);
        Assert.Equal(s_time2, ProjectLoadFileStateCache.GetFileTimeStamp(path));
    }

    [Fact]
    public void WithinScope_ReusesTimeStampUntilInvalidated()
    {
        var path = CreateFile(s_time1);
        using (ProjectLoadFileStateCache.BeginLoadScope())
        {
            Assert.Equal(s_time1, ProjectLoadFileStateCache.GetFileTimeStamp(path));

            Replace(path, s_time2);
            Assert.Equal(s_time1, ProjectLoadFileStateCache.GetFileTimeStamp(path));

            ProjectLoadFileStateCache.Invalidate();
            Assert.Equal(s_time2, ProjectLoadFileStateCache.GetFileTimeStamp(path));
        }
    }

    [Fact]
    public async Task OtherFlowsDuringLoad_ReadFileSystem()
    {
        var path = CreateFile(s_time1);
        using var startedLoad = new ManualResetEventSlim();
        using var changedFile = new ManualResetEventSlim();

        var load = Task.Run(() =>
        {
            using (ProjectLoadFileStateCache.BeginLoadScope())
            {
                Assert.Equal(s_time1, ProjectLoadFileStateCache.GetFileTimeStamp(path));
                startedLoad.Set();
                changedFile.Wait();
                Assert.Equal(s_time1, ProjectLoadFileStateCache.GetFileTimeStamp(path));
            }
        });

        startedLoad.Wait();
        Assert.True(ProjectLoadFileStateCache.HasSession);
        Replace(path, s_time2);
        Assert.Equal(s_time2, ProjectLoadFileStateCache.GetFileTimeStamp(path));
        changedFile.Set();
        await load;
    }

    [Fact]
    public void LaterLoad_RereadsFileSystem()
    {
        var path = CreateFile(s_time1);
        using (ProjectLoadFileStateCache.BeginLoadScope())
            Assert.Equal(s_time1, ProjectLoadFileStateCache.GetFileTimeStamp(path));

        Assert.False(ProjectLoadFileStateCache.HasSession);
        Replace(path, s_time2);

        using (ProjectLoadFileStateCache.BeginLoadScope())
            Assert.Equal(s_time2, ProjectLoadFileStateCache.GetFileTimeStamp(path));
    }

    [Fact]
    public async Task Linger_SharesCacheWithImmediatelyFollowingScopeThenDiscards()
    {
        ProjectLoadFileStateCache.LingerTime = TimeSpan.FromMilliseconds(200);
        var path = CreateFile(s_time1);

        using (ProjectLoadFileStateCache.BeginLoadScope())
            Assert.Equal(s_time1, ProjectLoadFileStateCache.GetFileTimeStamp(path));

        Replace(path, s_time2);

        using (ProjectLoadFileStateCache.BeginLoadScope())
            Assert.Equal(s_time1, ProjectLoadFileStateCache.GetFileTimeStamp(path));

        for (var i = 0; i < 100 && ProjectLoadFileStateCache.HasSession; i++)
            await Task.Delay(50);

        Assert.False(ProjectLoadFileStateCache.HasSession);
        Assert.Equal(s_time2, ProjectLoadFileStateCache.GetFileTimeStamp(path));
    }

    [Fact]
    public void NestedScopes_KeepCacheUntilOutermostEnds()
    {
        var path = CreateFile(s_time1);
        var outer = ProjectLoadFileStateCache.BeginLoadScope();
        using (ProjectLoadFileStateCache.BeginLoadScope())
            Assert.Equal(s_time1, ProjectLoadFileStateCache.GetFileTimeStamp(path));

        Replace(path, s_time2);
        Assert.Equal(s_time1, ProjectLoadFileStateCache.GetFileTimeStamp(path));

        outer.Dispose();
        outer.Dispose();
        Assert.False(ProjectLoadFileStateCache.HasSession);
    }

    [Fact]
    public void MissingFile_MatchesFileUtilitiesAndIsNotStickyForMvid()
    {
        var path = Path.Combine(Temp.CreateDirectory().Path, "missing.dll");
        using (ProjectLoadFileStateCache.BeginLoadScope())
        {
            Assert.Equal(FileUtilities.GetFileTimeStamp(path), ProjectLoadFileStateCache.GetFileTimeStamp(path));
            Assert.Equal(Guid.Empty, IsolatedAnalyzerReferenceSet.TryGetFileReferenceMvid(path));

            File.Copy(s_assembly1, path);
            ProjectLoadFileStateCache.Invalidate();
            Assert.Equal(AssemblyUtilities.ReadMvid(s_assembly1), IsolatedAnalyzerReferenceSet.TryGetFileReferenceMvid(path));
        }
    }

    [Fact]
    public void Mvid_CachedWithinLoadAndRereadAfterReplacement()
    {
        var mvid1 = AssemblyUtilities.ReadMvid(s_assembly1);
        var mvid2 = AssemblyUtilities.ReadMvid(s_assembly2);
        Assert.NotEqual(mvid1, mvid2);

        var path = CreateFile(s_time1, s_assembly1);
        using (ProjectLoadFileStateCache.BeginLoadScope())
        {
            Assert.Equal(mvid1, ProjectLoadFileStateCache.ReadMvid(path));

            Replace(path, s_time2, s_assembly2);
            Assert.Equal(mvid1, ProjectLoadFileStateCache.ReadMvid(path));

            ProjectLoadFileStateCache.Invalidate();
            Assert.Equal(mvid2, ProjectLoadFileStateCache.ReadMvid(path));
        }

        Replace(path, s_time1, s_assembly1);
        using (ProjectLoadFileStateCache.BeginLoadScope())
            Assert.Equal(mvid1, ProjectLoadFileStateCache.ReadMvid(path));
    }

    [Fact]
    public void EntryCap_PassesThroughWhenFull()
    {
        ProjectLoadFileStateCache.MaxEntries = 1;
        var cached = CreateFile(s_time1);
        var uncached = CreateFile(s_time1);
        using (ProjectLoadFileStateCache.BeginLoadScope())
        {
            ProjectLoadFileStateCache.GetFileTimeStamp(cached);
            ProjectLoadFileStateCache.GetFileTimeStamp(uncached);

            Replace(cached, s_time2);
            Replace(uncached, s_time2);
            Assert.Equal(s_time1, ProjectLoadFileStateCache.GetFileTimeStamp(cached));
            Assert.Equal(s_time2, ProjectLoadFileStateCache.GetFileTimeStamp(uncached));
        }
    }

    [Fact]
    public void ConcurrentReadsAndInvalidation_ReturnConsistentResults()
    {
        var paths = Enumerable.Range(0, 32).Select(_ => CreateFile(s_time1, s_assembly1)).ToArray();
        var expectedMvid = AssemblyUtilities.ReadMvid(s_assembly1);

        using (ProjectLoadFileStateCache.BeginLoadScope())
        {
            Parallel.For(0, 2000, new ParallelOptions { MaxDegreeOfParallelism = 8 }, i =>
            {
                if (i % 97 == 0)
                    ProjectLoadFileStateCache.Invalidate();

                var path = paths[i % paths.Length];
                Assert.Equal(s_time1, ProjectLoadFileStateCache.GetFileTimeStamp(path));
                Assert.Equal(expectedMvid, ProjectLoadFileStateCache.ReadMvid(path));
            });
        }

        Assert.False(ProjectLoadFileStateCache.HasSession);
    }
}
