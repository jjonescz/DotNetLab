using AwesomeAssertions;
using DotNetLab.Lab;
using Knapcode.MiniZip;
using System.IO.Compression;
using System.Runtime.InteropServices;

namespace DotNetLab;

[TestClass]
public sealed class NuGetDownloaderTests
{
    public required TestContext TestContext { get; set; }

    [TestMethod]
    public async Task IgnoresDuplicatePathsWhenLoadingDocumentation()
    {
        var package = new MemoryStream();
        using (var archive = new ZipArchive(package, ZipArchiveMode.Create, leaveOpen: true))
        {
            AddEntry(archive, "content/README.txt", "readme");
            AddEntry(archive, "content/readme.txt", "readme");
            AddEntry(archive, "lib/net11.0/Test.dll", "assembly");
            AddEntry(archive, "lib/net11.0/Test.XML", "documentation");
        }

        package.Position = 0;
        var assemblies = await NuGetUtil.GetAssembliesFromNupkgAsync(
            package,
            new SingleLevelNuGetDllFilter("lib", 2),
            "Test@1.0.0",
            path =>
            {
                package.Position = 0;
                using var archive = new ZipArchive(package, ZipArchiveMode.Read, leaveOpen: true);
                var entry = archive.GetEntry(path)!;
                var bytes = new byte[entry.Length];
                using var stream = entry.Open();
                stream.ReadExactly(bytes);
                return Task.FromResult(bytes);
            });

        var assembly = assemblies.Should().ContainSingle().Which;
        assembly.Name.Should().Be("Test");
        var documentation = await assembly.DocumentationLoader!();
        Encoding.UTF8.GetString(documentation.AsSpan()).Should().Be("documentation");
    }

    [TestMethod]
    public async Task DefersDocumentationLoadingUntilPrepared()
    {
        var loaded = false;
        var assembly = RefAssemblies.All[0];
        var references = RefAssemblyMetadata.Create(
        [
            new()
            {
                Name = assembly.Name,
                FileName = assembly.FileName,
                Bytes = assembly.Bytes,
                Source = "Test",
                DocumentationLoader = () =>
                {
                    loaded = true;
                    return Task.FromResult(ImmutableCollectionsMarshal.AsImmutableArray(
                        "<doc><members /></doc>"u8.ToArray()));
                },
            },
        ]);

        loaded.Should().BeFalse();
        await RefAssemblyMetadata.PrepareDocumentationAsync(references, TestContext.CancellationToken);
        loaded.Should().BeTrue();
    }

    [TestMethod]
    public async Task MemoizesDocumentationLoadingFailure()
    {
        var attempts = 0;
        var assembly = RefAssemblies.All[0];
        var references = RefAssemblyMetadata.Create(
        [
            new()
            {
                Name = assembly.Name,
                FileName = assembly.FileName,
                Bytes = assembly.Bytes,
                Source = "Test",
                DocumentationLoader = new Func<Task<ImmutableArray<byte>>>(() =>
                {
                    attempts++;
                    return attempts == 1
                        ? Task.FromException<ImmutableArray<byte>>(new IOException("Failed to load docs."))
                        : Task.FromResult(ImmutableCollectionsMarshal.AsImmutableArray(
                            "<doc><members /></doc>"u8.ToArray()));
                }).Memoize(),
            },
        ]);

        var first = await RefAssemblyMetadata.PrepareDocumentationAsync(
            references,
            TestContext.CancellationToken);
        first.Should().ContainSingle()
            .Which.Should().BeOfType<IOException>();

        var second = await RefAssemblyMetadata.PrepareDocumentationAsync(
            references,
            TestContext.CancellationToken);
        second.Should().ContainSingle()
            .Which.Should().BeOfType<IOException>();
        attempts.Should().Be(1);
    }

    [TestMethod]
    public async Task TreatsPackageTimeoutAsDocumentationFailure()
    {
        var assembly = RefAssemblies.All[0];
        var references = RefAssemblyMetadata.Create(
        [
            new()
            {
                Name = assembly.Name,
                FileName = assembly.FileName,
                Bytes = assembly.Bytes,
                Source = "Test",
                DocumentationLoader = () =>
                    Task.FromException<ImmutableArray<byte>>(new TaskCanceledException("Package request timed out.")),
            },
        ]);

        var errors = await RefAssemblyMetadata.PrepareDocumentationAsync(
            references,
            TestContext.CancellationToken);

        errors.Should().ContainSingle()
            .Which.Should().BeOfType<TaskCanceledException>();
    }

    [TestMethod]
    public async Task DeferredDocumentationDoesNotCaptureZipReader()
    {
        var package = new MemoryStream();
        using (var archive = new ZipArchive(package, ZipArchiveMode.Create, leaveOpen: true))
        {
            AddEntry(archive, "lib/net11.0/Test.dll", "assembly");
            AddEntry(archive, "lib/net11.0/Test.xml", "documentation");
        }

        package.Position = 0;
        using var reader = new ZipDirectoryReader(package, leaveOpen: true);
        var directory = await reader.ReadAsync();
        var assemblies = await NuGetUtil.GetAssembliesFromNupkgAsync(
            reader,
            directory,
            new SingleLevelNuGetDllFilter("lib", 2),
            "Test@1.0.0",
            _ => Task.FromResult(Encoding.UTF8.GetBytes("documentation")));

        reader.IsDisposed.Should().BeFalse();
        reader.Dispose();
        var assembly = assemblies.Should().ContainSingle().Which;
        var documentation = await assembly.DocumentationLoader!();
        Encoding.UTF8.GetString(documentation.AsSpan()).Should().Be("documentation");
    }

    [TestMethod]
    public async Task PassesActualDocumentationEntryNameToLoader()
    {
        var package = new MemoryStream();
        using (var archive = new ZipArchive(package, ZipArchiveMode.Create, leaveOpen: true))
        {
            AddEntry(archive, "lib/net11.0/Test.dll", "assembly");
            AddEntry(archive, "lib/net11.0/Test.XML", "documentation");
        }

        package.Position = 0;
        using var reader = new ZipDirectoryReader(package, leaveOpen: true);
        var directory = await reader.ReadAsync();
        string? actualPath = null;
        var assemblies = await NuGetUtil.GetAssembliesFromNupkgAsync(
            reader,
            directory,
            new SingleLevelNuGetDllFilter("lib", 2),
            "Test@1.0.0",
            path =>
            {
                actualPath = path;
                return Task.FromResult(Encoding.UTF8.GetBytes("documentation"));
            });

        await assemblies.Single().DocumentationLoader!();
        actualPath.Should().Be("lib/net11.0/Test.XML");
    }

    [TestMethod]
    public async Task MemoizesSuccessfulDocumentationLoad()
    {
        var package = new MemoryStream();
        using (var archive = new ZipArchive(package, ZipArchiveMode.Create, leaveOpen: true))
        {
            AddEntry(archive, "lib/net11.0/Test.dll", "assembly");
            AddEntry(archive, "lib/net11.0/Test.xml", "documentation");
        }

        package.Position = 0;
        using var reader = new ZipDirectoryReader(package, leaveOpen: true);
        var directory = await reader.ReadAsync();
        var attempts = 0;
        var assemblies = await NuGetUtil.GetAssembliesFromNupkgAsync(
            reader,
            directory,
            new SingleLevelNuGetDllFilter("lib", 2),
            "Test@1.0.0",
            _ =>
            {
                Interlocked.Increment(ref attempts);
                return Task.FromResult(Encoding.UTF8.GetBytes("documentation"));
            });
        var loader = assemblies.Should().ContainSingle().Which.DocumentationLoader!;

        var results = await Task.WhenAll(loader(), loader());
        Encoding.UTF8.GetString(results[0].AsSpan()).Should().Be("documentation");
        await loader();

        attempts.Should().Be(1);
    }

    [TestMethod]
    public async Task MemoizesFailedDocumentationLoad()
    {
        var package = new MemoryStream();
        using (var archive = new ZipArchive(package, ZipArchiveMode.Create, leaveOpen: true))
        {
            AddEntry(archive, "lib/net11.0/Test.dll", "assembly");
            AddEntry(archive, "lib/net11.0/Test.xml", "documentation");
        }

        package.Position = 0;
        using var reader = new ZipDirectoryReader(package, leaveOpen: true);
        var directory = await reader.ReadAsync();
        var attempts = 0;
        var assemblies = await NuGetUtil.GetAssembliesFromNupkgAsync(
            reader,
            directory,
            new SingleLevelNuGetDllFilter("lib", 2),
            "Test@1.0.0",
            _ =>
            {
                return Interlocked.Increment(ref attempts) == 1
                    ? Task.FromException<byte[]>(new IOException("Failed to load docs."))
                    : Task.FromResult(Encoding.UTF8.GetBytes("documentation"));
            });
        var loader = assemblies.Should().ContainSingle().Which.DocumentationLoader!;

        await FluentActions.Invoking(loader).Should().ThrowAsync<IOException>();
        await FluentActions.Invoking(loader).Should().ThrowAsync<IOException>();
        attempts.Should().Be(1);
    }

    [TestMethod]
    public async Task SkipsSourceAfterFirstConcurrentFailure()
    {
        var state = new NuGetSourceState();
        var attempts = 0;
        var failures = 0;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var tasks = Enumerable.Range(0, 20)
            .Select(_ => state.TryRunAsync<object>(
                async () =>
                {
                    Interlocked.Increment(ref attempts);
                    await gate.Task;
                    throw new HttpRequestException("Unavailable.");
                },
                static ex => ex is HttpRequestException,
                _ => Interlocked.Increment(ref failures)))
            .ToArray();

        await WaitForAsync(() => attempts == 1);
        gate.SetResult();
        var results = await Task.WhenAll(tasks);

        attempts.Should().Be(1);
        failures.Should().Be(1);
        results.Should().OnlyContain(static result => result == null);
        (await state.TryRunAsync<object>(
            () =>
            {
                Interlocked.Increment(ref attempts);
                return Task.FromResult<object?>(new());
            },
            static ex => ex is HttpRequestException,
            _ => Interlocked.Increment(ref failures))).Should().BeNull();
        attempts.Should().Be(1);

        var nextCompilationState = new NuGetSourceState();
        (await nextCompilationState.TryRunAsync<object>(
            () =>
            {
                Interlocked.Increment(ref attempts);
                return Task.FromResult<object?>(new());
            },
            static ex => ex is HttpRequestException,
            _ => Interlocked.Increment(ref failures))).Should().NotBeNull();
        attempts.Should().Be(2);
    }

    [TestMethod]
    public async Task ReleasesConcurrentCallsAfterSuccessfulProbe()
    {
        var state = new NuGetSourceState();
        var attempts = 0;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var tasks = Enumerable.Range(0, 20)
            .Select(_ => state.TryRunAsync<object>(
                async () =>
                {
                    Interlocked.Increment(ref attempts);
                    await gate.Task;
                    return new object();
                },
                static ex => ex is HttpRequestException,
                _ => Assert.Fail("Successful source should not be reported as failed.")))
            .ToArray();

        await WaitForAsync(() => attempts == 1);
        gate.SetResult();
        var results = await Task.WhenAll(tasks);

        attempts.Should().Be(20);
        results.Should().OnlyContain(static result => result != null);
    }

    [TestMethod]
    public async Task AcceptsSourceAfterLateSuccess()
    {
        var state = new NuGetSourceState();
        var attempts = 0;
        await state.TryRunAsync<object>(
            () =>
            {
                Interlocked.Increment(ref attempts);
                return Task.FromResult<object?>(new());
            },
            static ex => ex is HttpRequestException,
            _ => Assert.Fail("Successful source should not be reported as failed."));

        var failureStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFailure = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failure = state.TryRunAsync<object>(
            async () =>
            {
                Interlocked.Increment(ref attempts);
                failureStarted.SetResult();
                await releaseFailure.Task;
                throw new HttpRequestException("Unavailable.");
            },
            static ex => ex is HttpRequestException,
            _ => { });

        var successStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSuccess = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var success = state.TryRunAsync<object>(
            async () =>
            {
                Interlocked.Increment(ref attempts);
                successStarted.SetResult();
                await releaseSuccess.Task;
                return new object();
            },
            static ex => ex is HttpRequestException,
            _ => Assert.Fail("Successful source should not be reported as failed."));

        await Task.WhenAll(failureStarted.Task, successStarted.Task);
        releaseFailure.SetResult();
        (await failure).Should().BeNull();

        releaseSuccess.SetResult();
        (await success).Should().NotBeNull();

        (await state.TryRunAsync<object>(
            () =>
            {
                Interlocked.Increment(ref attempts);
                return Task.FromResult<object?>(new());
            },
            static ex => ex is HttpRequestException,
            _ => Assert.Fail("Successful source should not be reported as failed."))).Should().NotBeNull();
        attempts.Should().Be(4);
    }

    [TestMethod]
    public async Task QueuedCallsRecheckStateAfterProbe()
    {
        var state = new NuGetSourceState();
        var attempts = 0;
        var failures = 0;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scheduler = new ConcurrentExclusiveSchedulerPair(
            TaskScheduler.Default,
            maxConcurrencyLevel: 1).ExclusiveScheduler;

        var tasks = Enumerable.Range(0, 20)
            .Select(_ => Task.Factory.StartNew(
                () => state.TryRunAsync<object>(
                    async () =>
                    {
                        var attempt = Interlocked.Increment(ref attempts);
                        if (attempt == 1)
                        {
                            await gate.Task;
                            return new object();
                        }

                        throw new HttpRequestException("Unavailable.");
                    },
                    static ex => ex is HttpRequestException,
                    _ => Interlocked.Increment(ref failures)),
                CancellationToken.None,
                TaskCreationOptions.DenyChildAttach,
                scheduler).Unwrap())
            .ToArray();

        await WaitForAsync(() => attempts == 1);
        gate.SetResult();
        var results = await Task.WhenAll(tasks);

        attempts.Should().Be(2);
        failures.Should().Be(1);
        results.Should().ContainSingle(static result => result != null);
        results.Should().HaveCount(20);
        results.Count(static result => result == null).Should().Be(19);
    }

    private static void AddEntry(ZipArchive archive, string path, string content)
    {
        using var stream = archive.CreateEntry(path).Open();
        stream.Write(Encoding.UTF8.GetBytes(content));
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!condition())
        {
            await Task.Delay(10, cancellation.Token);
        }
    }
}
