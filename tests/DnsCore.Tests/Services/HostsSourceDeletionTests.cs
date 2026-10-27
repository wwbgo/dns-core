using System.Net;
using DnsCore.Models;
using DnsCore.Repositories;
using DnsCore.Services;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;

namespace DnsCore.Tests.Services;

public sealed class HostsSourceDeletionTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"dnscore-source-delete-{Guid.NewGuid():N}");
    private readonly CustomRecordStore _records;
    private readonly HostsSourceRecordStore _ownership;
    private readonly HostsSourceStore _sources;
    private readonly HostsImportService _importer;

    public HostsSourceDeletionTests()
    {
        Directory.CreateDirectory(_directory);
        _records = new CustomRecordStore(NullLogger<CustomRecordStore>.Instance,
            new JsonFileRepository(Path.Combine(_directory, "records.json")));
        _ownership = new HostsSourceRecordStore(NullLogger<HostsSourceRecordStore>.Instance,
            Path.Combine(_directory, "ownership.json"));
        _sources = new HostsSourceStore(NullLogger<HostsSourceStore>.Instance,
            Path.Combine(_directory, "sources.json"));
        _importer = new HostsImportService(NullLogger<HostsImportService>.Instance, _records,
            recordOwnershipStore: _ownership, sourceStore: _sources);
    }

    [Fact]
    public async Task DeleteSourceAsync_ShouldRemoveExclusiveRecordsAndPreserveSharedRecords()
    {
        var one = await _sources.AddAsync("one", "https://example.com/one", 60, 60);
        var two = await _sources.AddAsync("two", "https://example.com/two", 60, 120);
        await _importer.ImportTextAsync("10.0.0.9 manual.test", 60);
        await _importer.ImportSourceTextAsync(one.Id, "10.0.0.1 one.test\n10.0.0.2 shared.test", 60);
        await _importer.ImportSourceTextAsync(two.Id, "10.0.0.2 shared.test", 120);

        (await _importer.DeleteSourceAsync(one.Id)).Should().BeTrue();

        (await _sources.GetAsync(one.Id)).Should().BeNull();
        _records.Query("one.test", DnsRecordType.A).Should().BeNull();
        _records.Query("manual.test", DnsRecordType.A)!.Should().ContainSingle();
        _records.Query("shared.test", DnsRecordType.A)!.Should().ContainSingle().Which.TTL.Should().Be(120);
        (await _ownership.GetSourceRecordsAsync(one.Id)).Should().BeEmpty();
        (await _ownership.GetSourceIdsForRecordAsync("shared.test", DnsRecordType.A, "10.0.0.2"))
            .Should().Equal(two.Id);
        var reloaded = new HostsSourceStore(NullLogger<HostsSourceStore>.Instance,
            Path.Combine(_directory, "sources.json"));
        await reloaded.LoadAsync();
        (await reloaded.GetAsync(one.Id)).Should().BeNull();
        (await _importer.DeleteSourceAsync(two.Id)).Should().BeTrue();
        _records.Query("shared.test", DnsRecordType.A).Should().BeNull();
    }

    [Fact]
    public async Task DeleteSourceAsync_ShouldKeepConfigurationIfCleanupFails()
    {
        var source = await _sources.AddAsync("one", "https://example.com/one", 60, 60);
        await _importer.ImportSourceTextAsync(source.Id, "10.0.0.1 one.test", 60);
        var path = Path.Combine(_directory, "records.json");
        File.Move(path, path + ".saved");
        Directory.CreateDirectory(path);
        try
        {
            var delete = () => _importer.DeleteSourceAsync(source.Id);
            await delete.Should().ThrowAsync<InvalidOperationException>();
            (await _sources.GetAsync(source.Id)).Should().NotBeNull();
            (await _ownership.GetSourceRecordsAsync(source.Id)).Should().ContainSingle();
        }
        finally
        {
            Directory.Delete(path);
            File.Move(path + ".saved", path);
        }

        (await _importer.DeleteSourceAsync(source.Id)).Should().BeTrue();
        (await _sources.GetAsync(source.Id)).Should().BeNull();
        (await _ownership.GetSourceRecordsAsync(source.Id)).Should().BeEmpty();
    }

    [Fact]
    public async Task DeleteSourceAsync_ShouldNotBeUndoneByInflightDownload()
    {
        var source = await _sources.AddAsync("one", "https://example.com/one", 60, 60);
        using var handler = new DelayedHostsHandler();
        var importer = new HostsImportService(NullLogger<HostsImportService>.Instance, _records,
            new TestClientFactory(handler), recordOwnershipStore: _ownership, sourceStore: _sources);
        var download = importer.ImportUrlForSourceAsync(source.Id, source.Url, source.Ttl);
        await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            (await importer.DeleteSourceAsync(source.Id)).Should().BeTrue();
            handler.Release.TrySetResult();
            var finish = () => download;
            await finish.Should().ThrowAsync<InvalidOperationException>();
            _records.Count.Should().Be(0);
            (await _ownership.GetSourceRecordsAsync(source.Id)).Should().BeEmpty();
        }
        finally
        {
            handler.Release.TrySetResult();
        }
    }

    [Fact]
    public async Task ClearOrphanedSourcesAsync_ShouldCleanOldDeletedSourcesAndPreserveActiveOwners()
    {
        var active = await _sources.AddAsync("active", "https://example.com/active", 60, 120);
        var legacyImporter = new HostsImportService(NullLogger<HostsImportService>.Instance, _records,
            recordOwnershipStore: _ownership);
        await legacyImporter.ImportSourceTextAsync("deleted-one", "10.0.0.1 old.test\n10.0.0.2 shared.test", 60);
        await legacyImporter.ImportSourceTextAsync("deleted-two", "10.0.0.1 old.test", 120);
        await _importer.ImportSourceTextAsync(active.Id, "10.0.0.2 shared.test", 120);
        await _importer.ImportTextAsync("10.0.0.9 file.test", 60);

        var result = await _importer.ClearOrphanedSourcesAsync();

        result.Errors.Should().BeEmpty();
        _records.Query("old.test", DnsRecordType.A).Should().BeNull();
        _records.Query("shared.test", DnsRecordType.A)!.Should().ContainSingle().Which.TTL.Should().Be(120);
        _records.Query("file.test", DnsRecordType.A)!.Should().ContainSingle();
        (await _ownership.GetSourceRecordsAsync("deleted-one")).Should().BeEmpty();
        (await _ownership.GetSourceRecordsAsync("deleted-two")).Should().BeEmpty();
        (await _ownership.GetSourceRecordsAsync(active.Id)).Should().ContainSingle();
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private sealed class TestClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class DelayedHostsHandler : HttpMessageHandler
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Started.TrySetResult();
            await Release.Task.WaitAsync(token);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("10.0.0.1 late.test") };
        }
    }
}
