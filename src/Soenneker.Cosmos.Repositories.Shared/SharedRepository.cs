using Soenneker.Cosmos.Repository.Dtos;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Soenneker.Constants.Data;
using Soenneker.Cosmos.Container.Abstract;
using Soenneker.Cosmos.Repositories.Shared.Abstract;
using Soenneker.Cosmos.Repository;
using Soenneker.Dtos.IdPartitionPair;
using Soenneker.Utils.BackgroundQueue.Abstract;
using Soenneker.Utils.Method;
using Soenneker.Utils.UserContext.Abstract;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Soenneker.Documents.Typed;
using Soenneker.Extensions.ValueTask;
using Soenneker.Utils.MemoryStream.Abstract;
using Soenneker.ConcurrentProcessing.Executor;

namespace Soenneker.Cosmos.Repositories.Shared;

public abstract class SharedRepository<TDocument> : CosmosRepository<TDocument>, ISharedRepository<TDocument> where TDocument : TypedDocument
{
    private static readonly Action<ILogger, string?, string, double, Exception?> _logDeleteDocuments =
        LoggerMessage.Define<string?, string, double>(LogLevel.Warning, default,
            "-- COSMOS: {method} (General.{type}Document) w/ {delayMs}ms delay between docs");

    private static readonly Action<ILogger, string?, string, Exception?> _logFinishedDocuments =
        LoggerMessage.Define<string?, string>(LogLevel.Debug, default,
            "-- COSMOS: Finished {method} (General.{type}Document)");

    private static readonly Action<ILogger, string?, string, double, Exception?> _logDeletePage =
        LoggerMessage.Define<string?, string, double>(LogLevel.Warning, default,
            "-- COSMOS: {method} (General.{type}) w/ {delayMs}ms delay between docs");

    private static readonly Action<ILogger, int, Exception?> _logRows =
        LoggerMessage.Define<int>(LogLevel.Debug, default,
            "Number of rows to be deleted in page: {rows}");

    private static readonly Action<ILogger, string?, string, Exception?> _logFinishedPage =
        LoggerMessage.Define<string?, string>(LogLevel.Debug, default,
            "-- COSMOS: Finished {method} (General.{type})");

    private Expression<Func<TDocument, bool>>? _entityFilter;
    private Expression<Func<TDocument, bool>> EntityFilter => _entityFilter ??= c => c.EntityType == EntityType;
    private static readonly Expression<Func<TDocument, DateTimeOffset>> _createdAt = c => c.CreatedAt;

    private static readonly Expression<Func<TDocument, IdPartitionPair>> _idAndPartition = static c => new IdPartitionPair
    {
        Id = c.DocumentId!,
        PartitionKey = c.PartitionKey!
    };

    protected abstract string EntityType { get; }

    [RequiresUnreferencedCode("Reflection serialization requires preserved document members. Supply a generated JsonSerializerContext instead.")]
    [RequiresDynamicCode("Reflection serialization can require runtime code generation. Supply a generated JsonSerializerContext instead.")]
    protected SharedRepository(ICosmosContainerUtil cosmosContainerUtil, IConfiguration config, ILogger<SharedRepository<TDocument>> logger,
        IUserContext userContext, IBackgroundQueue backgroundQueue, IMemoryStreamUtil memoryStreamUtil) : base(cosmosContainerUtil, config, logger, userContext,
        backgroundQueue, memoryStreamUtil)
    {
    }

    protected SharedRepository(ICosmosContainerUtil cosmosContainerUtil, IConfiguration config, ILogger<SharedRepository<TDocument>> logger,
        IUserContext userContext, IBackgroundQueue backgroundQueue, IMemoryStreamUtil memoryStreamUtil,
        JsonSerializerContext jsonContext)
        : base(cosmosContainerUtil, config, logger, userContext, backgroundQueue, memoryStreamUtil, jsonContext)
    {
    }

    public override async ValueTask<List<TDocument>> GetAll(double? delayMs = null,
        CosmosReadOptions? readOptions = null, CancellationToken cancellationToken = default)
    {
        IQueryable<TDocument> query = await BuildQueryable(readOptions: readOptions, cancellationToken: cancellationToken)
            .NoSync();

        query = query.Where(EntityFilter);

        return await GetItems(query, delayMs, cancellationToken: cancellationToken)
            .NoSync();
    }

    public new async ValueTask<bool> Any(CosmosReadOptions? readOptions = null, CancellationToken cancellationToken = default)
    {
        IQueryable<TDocument> query = await BuildQueryable(readOptions: readOptions, cancellationToken: cancellationToken)
            .NoSync();

        query = query.Where(EntityFilter);

        return await Exists(query, cancellationToken: cancellationToken)
            .NoSync();
    }

    public new async ValueTask<bool> None(CosmosReadOptions? readOptions = null, CancellationToken cancellationToken = default)
    {
        return !await Any(readOptions, cancellationToken: cancellationToken)
            .NoSync();
    }

    public new async ValueTask<int> Count(CosmosReadOptions? readOptions = null, CancellationToken cancellationToken = default)
    {
        IQueryable<TDocument> query = await BuildQueryable(readOptions: readOptions, cancellationToken: cancellationToken)
            .NoSync();

        query = query.Where(EntityFilter);

        return await Count(query, cancellationToken: cancellationToken)
            .NoSync();
    }

    public override async ValueTask<List<IdPartitionPair>> GetAllIds(double? delayMs = null,
        CosmosReadOptions? readOptions = null, CancellationToken cancellationToken = default)
    {
        IQueryable<TDocument> query = await BuildQueryable(readOptions: readOptions, cancellationToken: cancellationToken);

        query = query.Where(EntityFilter);

        return await GetIds(query, delayMs, cancellationToken)
            .NoSync();
    }

    public override async ValueTask DeleteAll(double? delayMs = null, bool useQueue = false,
        CosmosWriteOptions? writeOptions = null, CancellationToken cancellationToken = default)
    {
        EnsureUnconditionalDeleteAllowed(writeOptions);
        if (Logger.IsEnabled(LogLevel.Warning))
            _logDeleteDocuments(Logger, MethodUtil.Get(), EntityType,
                delayMs.GetValueOrDefault(), null);

        List<IdPartitionPair> ids = await GetAllIds(delayMs, cancellationToken: cancellationToken)
            .NoSync();

        await DeleteIds(ids, delayMs, useQueue, writeOptions, cancellationToken: cancellationToken)
            .NoSync();

        if (Logger.IsEnabled(LogLevel.Debug))
            _logFinishedDocuments(Logger, MethodUtil.Get(), EntityType, null);
    }

    public override async ValueTask DeleteAllPaged(int pageSize = DataConstants.DefaultCosmosPageSize, double? delayMs = null, bool useQueue = false,
        CosmosWriteOptions? writeOptions = null, CancellationToken cancellationToken = default)
    {
        EnsureUnconditionalDeleteAllowed(writeOptions);
        if (Logger.IsEnabled(LogLevel.Warning))
            _logDeletePage(Logger, MethodUtil.Get(), typeof(TDocument).Name,
                delayMs.GetValueOrDefault(), null);

        IQueryable<TDocument> query = await BuildPagedQueryable(pageSize, cancellationToken: cancellationToken)
            .NoSync();
        query = query.Where(EntityFilter);
        query = query.OrderBy(_createdAt);

        var newQuery = query.Select(c => new { c.DocumentId, c.PartitionKey });

        await ExecuteOnGetItemsPaged(newQuery, async results =>
            {
                if (Logger.IsEnabled(LogLevel.Debug))
                    _logRows(Logger, results.Count, null);

                foreach (var result in results)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    await DeleteItem(result.DocumentId!, result.PartitionKey!, useQueue, writeOptions, cancellationToken: cancellationToken)
                        .NoSync();
                }
            }, cancellationToken: cancellationToken)
            .NoSync();

        if (Logger.IsEnabled(LogLevel.Debug))
            _logFinishedPage(Logger, MethodUtil.Get(), typeof(TDocument).Name, null);
    }

    public override async ValueTask DeleteAllPagedParallel(int maxConcurrency, int pageSize = DataConstants.DefaultCosmosPageSize,
        CosmosWriteOptions? writeOptions = null, CancellationToken cancellationToken = default)
    {
        EnsureUnconditionalDeleteAllowed(writeOptions);
        System.ArgumentOutOfRangeException.ThrowIfLessThan(maxConcurrency, 1);

        Microsoft.Azure.Cosmos.Container container = await Container(cancellationToken).NoSync();
        IQueryable<TDocument> query = await BuildPagedQueryable(pageSize, cancellationToken: cancellationToken).NoSync();
        query = query.Where(EntityFilter)
                     .OrderBy(_createdAt);
        IQueryable<IdPartitionPair> projected = query.Select(_idAndPartition);

        var executor = new ConcurrentProcessingExecutor(maxConcurrency, Logger);

        await ExecuteOnGetItemsPaged(projected, async results =>
        {
            await executor.Execute(results, async (result, ct) =>
            {
                await DeleteItemWithContainer(container, result.Id!, result.PartitionKey!, useQueue: false, writeOptions, ct: ct).NoSync();
            }, cancellationToken).NoSync();
        }, cancellationToken: cancellationToken).NoSync();
    }

    private void EnsureUnconditionalDeleteAllowed(CosmosWriteOptions? writeOptions)
    {
        if (DefaultWriteOptions?.RequireETag == true || writeOptions?.RequireETag == true)
            throw new System.InvalidOperationException("This operation requires an ETag. Use an IfMatch method or MutateItem.");
    }

}
