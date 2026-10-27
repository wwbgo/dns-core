using DnsCore.Models;
using DnsCore.Repositories;
using DnsCore.Services;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;

namespace DnsCore.Tests.Services;

public sealed class HostsCleanupRegressionTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"dnscore-cleanup-{Guid.NewGuid():N}");
    private readonly string _recordPath;
    private readonly string _ownershipPath;
    private readonly JsonFileRepository _repository;
    private readonly CustomRecordStore _store;
    private readonly HostsSourceRecordStore _ownership;
    private readonly HostsImportService _service;

    public HostsCleanupRegressionTests()
    {
        Directory.CreateDirectory(_directory);
        _recordPath = Path.Combine(_directory, "records.json");
        _ownershipPath = Path.Combine(_directory, "ownership.json");
        _repository = new JsonFileRepository(_recordPath);
        _store = new CustomRecordStore(NullLogger<CustomRecordStore>.Instance, _repository);
        _ownership = new HostsSourceRecordStore(NullLogger<HostsSourceRecordStore>.Instance, _ownershipPath);
        _service = new HostsImportService(
            NullLogger<HostsImportService>.Instance, _store, recordOwnershipStore: _ownership);
    }

    [Theory]
    [InlineData(60)]
    [InlineData(120)]
    public async Task ClearSourceAsync_ShouldNotClaimOrDeleteExistingManualRecord(int sourceTtl)
    {
        var manual = new DnsRecord { Domain = "manual.test", Type = DnsRecordType.A, Value = "10.0.0.1", TTL = 60 };
        await _store.AddRecordAsync(manual);
        await _service.ImportSourceTextAsync("one", "10.0.0.1 manual.test", sourceTtl);
        await _service.ImportSourceTextAsync("one", "10.0.0.1 manual.test", sourceTtl + 60);

        var result = await _service.ClearSourceAsync("one");

        result.Errors.Should().BeEmpty();
        result.Removed.Should().Be(0);
        _store.Query("manual.test", DnsRecordType.A).Should().Equal(manual);
        (await _ownership.GetSourceRecordsAsync("one")).Should().BeEmpty();
        (await _repository.LoadAllAsync()).Should().Equal(manual);
    }

    [Fact]
    public async Task ClearSourceAsync_ShouldPreserveExistingOneTimeImport()
    {
        await _service.ImportTextAsync("10.0.0.1 file.test", 60);
        await _service.ImportSourceTextAsync("one", "10.0.0.1 file.test", 120);
        await _service.ClearSourceAsync("one");

        _store.Query("file.test", DnsRecordType.A)!.Should().ContainSingle().Which.TTL.Should().Be(60);
        (await _ownership.GetSourceRecordsAsync("one")).Should().BeEmpty();
        (await _ownership.GetSourceIdsForRecordAsync("file.test", DnsRecordType.A, "10.0.0.1"))
            .Should().Equal(HostsImportService.HostsFileImportSourceId);
    }

    [Theory]
    [InlineData(60, 120)]
    [InlineData(120, 60)]
    public async Task ImportSourceTextAsync_ShouldMergeSharedRecordUsingSmallestTtl(int firstTtl, int secondTtl)
    {
        await _service.ImportSourceTextAsync("one", "10.0.0.1 shared.test", firstTtl);
        await _service.ImportSourceTextAsync("two", "10.0.0.1 shared.test", secondTtl);
        await _service.ImportSourceTextAsync("one", "10.0.0.1 shared.test", firstTtl);

        _store.Query("shared.test", DnsRecordType.A)!.Should().ContainSingle().Which.TTL.Should().Be(60);
        var result = await _service.ClearSourceAsync("one");
        result.Errors.Should().BeEmpty();
        result.Retained.Should().Be(1);
        _store.Query("shared.test", DnsRecordType.A)!.Should().ContainSingle().Which.TTL.Should().Be(secondTtl);
        await _service.ClearSourceAsync("two");
        _store.Query("shared.test", DnsRecordType.A).Should().BeNull();
        (await _repository.LoadAllAsync()).Should().BeEmpty();
        (await _ownership.GetSourceIdsForRecordAsync("shared.test", DnsRecordType.A, "10.0.0.1"))
            .Should().BeEmpty();
    }

    [Fact]
    public async Task ClearSourceAsync_ShouldCleanLegacyDuplicateTtlVariants()
    {
        await _store.AddRecordAsync(new DnsRecord { Domain = "legacy.test", Type = DnsRecordType.A, Value = "10.0.0.1", TTL = 60 });
        await _store.AddRecordAsync(new DnsRecord { Domain = "legacy.test", Type = DnsRecordType.A, Value = "10.0.0.1", TTL = 120 });
        await _ownership.AddOwnershipAsync("one", new HostsOwnedRecord("legacy.test", DnsRecordType.A, "10.0.0.1", 60));
        await _ownership.AddOwnershipAsync("two", new HostsOwnedRecord("legacy.test", DnsRecordType.A, "10.0.0.1", 120));
        await _ownership.SaveAsync();

        await _service.ClearSourceAsync("one");
        await _service.ClearSourceAsync("two");

        _store.Query("legacy.test", DnsRecordType.A).Should().BeNull();
        (await _repository.LoadAllAsync()).Should().BeEmpty();
        (await _ownership.GetSourceIdsForRecordAsync("legacy.test", DnsRecordType.A, "10.0.0.1"))
            .Should().BeEmpty();
    }

    [Fact]
    public async Task ClearSourceAsync_ShouldReportRecordSaveFailureAndKeepOwnershipForRetry()
    {
        await _service.ImportSourceTextAsync("one", "10.0.0.1 retry.test", 60);
        using (var fileLock = new BlockedFilePath(_recordPath))
        {
            var failed = await _service.ClearSourceAsync("one");
            failed.Errors.Should().ContainSingle();
            failed.Removed.Should().Be(0);
            (await _ownership.GetSourceRecordsAsync("one")).Should().ContainSingle();
        }

        (await _repository.LoadAllAsync()).Should().ContainSingle();
        var reloadedOwnership = new HostsSourceRecordStore(NullLogger<HostsSourceRecordStore>.Instance, _ownershipPath);
        await reloadedOwnership.LoadAsync();
        (await reloadedOwnership.GetSourceRecordsAsync("one")).Should().ContainSingle();

        var retry = await _service.ClearSourceAsync("one");
        retry.Errors.Should().BeEmpty();
        (await _repository.LoadAllAsync()).Should().BeEmpty();
        (await _ownership.GetSourceRecordsAsync("one")).Should().BeEmpty();
    }

    [Fact]
    public async Task ClearSourceAsync_ShouldRetainOwnershipWhenOwnershipSaveFails()
    {
        await _service.ImportSourceTextAsync("one", "10.0.0.1 retry.test", 60);
        using (var fileLock = new BlockedFilePath(_ownershipPath))
        {
            var clear = () => _service.ClearSourceAsync("one");
            await clear.Should().ThrowAsync<Exception>()
                .Where(ex => ex is IOException || ex is UnauthorizedAccessException);
            (await _ownership.GetSourceRecordsAsync("one")).Should().ContainSingle();
        }

        var retry = await _service.ClearSourceAsync("one");
        retry.Errors.Should().BeEmpty();
        (await _ownership.GetSourceRecordsAsync("one")).Should().BeEmpty();
        (await _repository.LoadAllAsync()).Should().BeEmpty();
    }

    [Theory]
    [InlineData("10.0.0.1 stable.test", 1)]
    [InlineData("10.0.0.1 stable.test\n10.0.0.2 stable.test", 2)]
    public async Task ImportSourceTextAsync_ShouldNotRewriteUnchangedRecords(string hosts, int count)
    {
        await _service.ImportSourceTextAsync("one", hosts, 60);
        using var fileLock = new BlockedFilePath(_recordPath);

        var result = await _service.ImportSourceTextAsync("one", hosts, 60);

        result.Errors.Should().BeEmpty();
        result.SkippedDuplicates.Should().Be(count);
        _store.Query("stable.test", DnsRecordType.A)!.Should().HaveCount(count)
            .And.OnlyContain(record => record.TTL == 60);
    }

    [Fact]
    public async Task ClearSourceAsync_ShouldWaitForInflightRecordSaveFailure()
    {
        var repository = new BlockedSaveRepository(_repository);
        var store = new CustomRecordStore(NullLogger<CustomRecordStore>.Instance, repository);
        var service = new HostsImportService(
            NullLogger<HostsImportService>.Instance, store, recordOwnershipStore: _ownership);
        await service.ImportSourceTextAsync("one", "10.0.0.1 pending.test", 60);
        repository.BlockWrites = true;
        var removal = store.RemoveRecordAsync("pending.test", DnsRecordType.A, "10.0.0.1");
        await repository.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            var cleanup = service.ClearSourceAsync("one");
            repository.Release.TrySetResult();
            await removal;
            var result = await cleanup;

            result.Errors.Should().ContainSingle();
            (await _ownership.GetSourceRecordsAsync("one")).Should().ContainSingle();
            (await _repository.LoadAllAsync()).Should().ContainSingle();
        }
        finally
        {
            repository.Release.TrySetResult();
            await removal;
        }
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private sealed class BlockedSaveRepository(IDnsRecordRepository inner) : IDnsRecordRepository
    {
        public bool BlockWrites { get; set; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<IEnumerable<DnsRecord>> LoadAllAsync() => inner.LoadAllAsync();
        public Task AddAsync(DnsRecord record) => inner.AddAsync(record);
        public Task DeleteAsync(string domain, DnsRecordType type) => inner.DeleteAsync(domain, type);
        public Task ClearAsync() => inner.ClearAsync();

        public async Task SaveAllAsync(IEnumerable<DnsRecord> records)
        {
            if (BlockWrites)
            {
                Started.TrySetResult();
                await Release.Task;
                throw new IOException("Simulated delayed persistence failure");
            }
            await inner.SaveAllAsync(records);
        }
    }

    private sealed class BlockedFilePath : IDisposable
    {
        private readonly string _path;

        public BlockedFilePath(string path)
        {
            _path = path;
            // 用目录阻止写入/替换，同时保留原文件，避免依赖平台的文件锁语义。
            File.Move(path, path + ".saved");
            Directory.CreateDirectory(path);
        }

        public void Dispose()
        {
            Directory.Delete(_path);
            File.Move(_path + ".saved", _path);
        }
    }
}
