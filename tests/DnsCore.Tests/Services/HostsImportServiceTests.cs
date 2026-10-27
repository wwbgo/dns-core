using DnsCore.Models;
using DnsCore.Repositories;
using DnsCore.Services;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;

namespace DnsCore.Tests.Services;

public sealed class HostsImportServiceTests
{
    [Fact]
    public async Task ImportTextAsync_ShouldSkipExistingAndDuplicateRecords()
    {
        var storeLogger = new Mock<ILogger<CustomRecordStore>>();
        var importLogger = new Mock<ILogger<HostsImportService>>();
        var store = new CustomRecordStore(storeLogger.Object);
        store.AddRecord(new DnsRecord
        {
            Domain = "app.local",
            Type = DnsRecordType.A,
            Value = "10.0.0.1",
            TTL = 60
        });

        var service = new HostsImportService(importLogger.Object, store);

        const string hosts = """
            10.0.0.1 app.local
            10.0.0.2 app.local
            10.0.0.2 app.local
            10.0.0.3 other.local
            """;

        var result = await service.ImportTextAsync(hosts, ttl: 60);

        result.Imported.Should().Be(2);
        result.SkippedDuplicates.Should().Be(2);
        store.Query("app.local", DnsRecordType.A)!.Should().HaveCount(2);
        store.Query("other.local", DnsRecordType.A)!.Should().ContainSingle();
    }

    [Fact]
    public async Task ClearSourceAsync_ShouldRemoveOnlySourceOwnedRecords()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"dnscore-hosts-clear-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "ownership.json");
        var repository = new JsonFileRepository(Path.Combine(directory, "records.json"));
        var store = new CustomRecordStore(new Mock<ILogger<CustomRecordStore>>().Object, repository);
        var ownership = new HostsSourceRecordStore(new Mock<ILogger<HostsSourceRecordStore>>().Object, path);
        var service = new HostsImportService(
            new Mock<ILogger<HostsImportService>>().Object, store, null, false, ownership);

        try
        {
            await store.AddRecordAsync(new DnsRecord
            {
                Domain = "app.local", Type = DnsRecordType.A, Value = "10.0.0.9", TTL = 60
            });
            await service.ImportSourceTextAsync("source-1", """
                10.0.0.1 app.local
                10.0.0.2 shared.local
                2001:db8::1 v6.local
                """, 60);
            await service.ImportSourceTextAsync("source-2", """
                10.0.0.2 shared.local
                10.0.0.3 other.local
                """, 60);
            await service.ImportTextAsync("10.0.0.2 shared.local\n10.0.0.4 file.local", 60);

            var result = await service.ClearSourceAsync("source-1");

            result.Removed.Should().Be(2);
            result.Retained.Should().Be(1);
            result.Errors.Should().BeEmpty();
            store.Query("app.local", DnsRecordType.A)!.Should().ContainSingle()
                .Which.Value.Should().Be("10.0.0.9");
            store.Query("v6.local", DnsRecordType.AAAA).Should().BeNull();
            store.Query("shared.local", DnsRecordType.A)!.Should().ContainSingle();
            store.Query("other.local", DnsRecordType.A)!.Should().ContainSingle();
            store.Query("file.local", DnsRecordType.A)!.Should().ContainSingle();
            (await ownership.GetSourceRecordsAsync("source-1")).Should().BeEmpty();
            (await ownership.GetSourceIdsForRecordAsync("shared.local", DnsRecordType.A, "10.0.0.2"))
                .Should().Equal("source-2");

            var reloadedStore = new CustomRecordStore(new Mock<ILogger<CustomRecordStore>>().Object, repository);
            await reloadedStore.LoadFromPersistenceAsync();
            reloadedStore.Query("app.local", DnsRecordType.A)!.Should().ContainSingle()
                .Which.Value.Should().Be("10.0.0.9");
            reloadedStore.Query("v6.local", DnsRecordType.AAAA).Should().BeNull();
            var reloadedOwnership = new HostsSourceRecordStore(
                new Mock<ILogger<HostsSourceRecordStore>>().Object, path);
            await reloadedOwnership.LoadAsync();
            (await reloadedOwnership.GetSourceRecordsAsync("source-1")).Should().BeEmpty();
            (await reloadedOwnership.GetSourceIdsForRecordAsync("shared.local", DnsRecordType.A, "10.0.0.2"))
                .Should().Equal("source-2");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ClearSourceAsync_ShouldAllowSourceToImportAgain()
    {
        var path = Path.Combine(Path.GetTempPath(), $"dnscore-hosts-reimport-{Guid.NewGuid():N}.json");
        var store = new CustomRecordStore(new Mock<ILogger<CustomRecordStore>>().Object);
        var ownership = new HostsSourceRecordStore(new Mock<ILogger<HostsSourceRecordStore>>().Object, path);
        var service = new HostsImportService(
            new Mock<ILogger<HostsImportService>>().Object, store, null, false, ownership);

        try
        {
            await service.ImportSourceTextAsync("source-1", "10.0.0.1 app.local", 60);
            await service.ClearSourceAsync("source-1");
            var emptyResult = await service.ClearSourceAsync("source-1");
            emptyResult.Removed.Should().Be(0);
            emptyResult.Retained.Should().Be(0);
            emptyResult.Errors.Should().BeEmpty();

            var result = await service.ImportSourceTextAsync("source-1", "10.0.0.1 app.local", 60);

            result.Imported.Should().Be(1);
            store.Query("app.local", DnsRecordType.A)!.Should().ContainSingle()
                .Which.Value.Should().Be("10.0.0.1");
            (await ownership.GetSourceIdsForRecordAsync("app.local", DnsRecordType.A, "10.0.0.1"))
                .Should().Equal("source-1");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task ImportSourceTextAsync_ShouldUpdateAndCleanupOwnedRecords()
    {
        var path = Path.Combine(Path.GetTempPath(), $"dnscore-hosts-own-{Guid.NewGuid():N}.json");

        try
        {
            var storeLogger = new Mock<ILogger<CustomRecordStore>>();
            var importLogger = new Mock<ILogger<HostsImportService>>();
            var ownershipLogger = new Mock<ILogger<HostsSourceRecordStore>>();
            var store = new CustomRecordStore(storeLogger.Object);
            var ownership = new HostsSourceRecordStore(ownershipLogger.Object, path);
            var service = new HostsImportService(importLogger.Object, store, null, false, ownership);

            const string first = """
                10.0.0.1 app.local
                10.0.0.2 old.local
                """;
            const string second = """
                10.0.0.1 app.local
                10.0.0.3 new.local
                """;

            var firstResult = await service.ImportSourceTextAsync("source-1", first, ttl: 60);
            firstResult.Imported.Should().Be(2);
            store.Query("app.local", DnsRecordType.A)![0].TTL.Should().Be(60);
            store.Query("old.local", DnsRecordType.A).Should().NotBeNull();

            store.Clear();
            var reimportResult = await service.ImportSourceTextAsync("source-1", first, ttl: 60);
            reimportResult.Imported.Should().Be(2);
            store.Query("app.local", DnsRecordType.A).Should().NotBeNull();
            store.Query("old.local", DnsRecordType.A).Should().NotBeNull();

            var secondResult = await service.ImportSourceTextAsync("source-1", second, ttl: 120);

            secondResult.Imported.Should().Be(1);
            store.Query("app.local", DnsRecordType.A)![0].TTL.Should().Be(120);
            store.Query("old.local", DnsRecordType.A).Should().BeNull();
            store.Query("new.local", DnsRecordType.A).Should().NotBeNull();

            var reloadedOwnership = new HostsSourceRecordStore(ownershipLogger.Object, path);
            await reloadedOwnership.LoadAsync();
            var owners = await reloadedOwnership.GetSourceIdsForRecordAsync(
                "app.local", DnsRecordType.A, "10.0.0.1");
            owners.Should().Contain("source-1");
        }
        finally
        {
            File.Delete(path);
        }
    }
}
