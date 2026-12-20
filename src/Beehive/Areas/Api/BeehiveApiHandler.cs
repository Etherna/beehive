// Copyright 2021-present Etherna SA
// This file is part of Beehive.
// 
// Beehive is free software: you can redistribute it and/or modify it under the terms of the
// GNU Affero General Public License as published by the Free Software Foundation,
// either version 3 of the License, or (at your option) any later version.
// 
// Beehive is distributed in the hope that it will be useful, but WITHOUT ANY WARRANTY;
// without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See the GNU Affero General Public License for more details.
// 
// You should have received a copy of the GNU Affero General Public License along with Beehive.
// If not, see <https://www.gnu.org/licenses/>.

using Etherna.Beehive.Areas.Api.DtoModels;
using Etherna.Beehive.Areas.Api.InputModels;
using Etherna.Beehive.Configs;
using Etherna.Beehive.Domain.Models;
using Etherna.Beehive.Persistence;
using Etherna.Beehive.Services.Domain;
using Etherna.Beehive.Services.Extensions;
using Etherna.Beehive.Services.Utilities;
using Etherna.MongoDB.Driver.Linq;
using Etherna.SwarmSdk.Models;
using Microsoft.AspNetCore.Http;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Etherna.Beehive.Areas.Api
{
    public sealed class BeehiveApiHandler(
        IBeehiveDbContext beehiveDbContext,
        IBeeNodeLiveManager beeNodeLiveManager,
        IBeeNodeService beeNodeService,
        IChunksMigrationService chunksMigrationService,
        INodePinsImportService nodePinsImportService,
        IPinsCheckService pinsCheckService)
        : IBeehiveApiHandler
    {
        public async Task<IResult> AddBeeNodeAsync(BeeNodeInput nodeInput)
        {
            ArgumentNullException.ThrowIfNull(nodeInput);

            await beeNodeService.AddNodeAsync(
                new Uri(nodeInput.ConnectionString, UriKind.Absolute),
                nodeInput.EnableBatchCreation);

            return Results.Created();
        }

        public async Task<IResult> CountDeprecatedChunksAsync(CancellationToken cancellationToken)
        {
            var count = await chunksMigrationService.CountDeprecatedChunksAsync(cancellationToken);

            return Results.Json(
                new DeprecatedChunksDto(count.LegacyChunks, count.GridFsFiles),
                CommonConsts.BeehiveV04JsonSerializerOptions);
        }

        public async Task<IResult> DeleteNodePinsImportsAsync(string id, bool? failed)
        {
            ArgumentNullException.ThrowIfNull(id);

            var deletedImports = await nodePinsImportService.DeleteImportsAsync(id, failed);

            return Results.Json(
                deletedImports,
                CommonConsts.BeehiveV04JsonSerializerOptions);
        }

        public async Task<IResult> DeletePinsChecksAsync(bool? failed, CancellationToken cancellationToken)
        {
            var deletedChecks = await pinsCheckService.DeleteChecksAsync(failed, cancellationToken);

            return Results.Json(
                deletedChecks,
                CommonConsts.BeehiveV04JsonSerializerOptions);
        }

        public async Task<IResult> FindByIdAsync(string id)
        {
            var node = await beehiveDbContext.BeeNodes.FindOneAsync(id);
            var nodeInstance = await beeNodeLiveManager.GetBeeNodeLiveInstanceAsync(node.Id);

            return Results.Json(
                new BeeNodeDto(
                    node.Id,
                    nodeInstance.Status.ConnectedPeers,
                    node.ConnectionString,
                    nodeInstance.Status.Errors,
                    nodeInstance.Status.Addresses?.Ethereum,
                    nodeInstance.Status.HeartbeatTimeStamp,
                    nodeInstance.Status.IsAlive,
                    node.IsBatchCreationEnabled,
                    nodeInstance.Status.IsIsolated,
                    nodeInstance.Status.IsReachable,
                    nodeInstance.Status.IsWarmingUp,
                    nodeInstance.Status.Addresses?.Overlay,
                    nodeInstance.Status.Addresses?.PssPublicKey,
                    nodeInstance.Status.Addresses?.PublicKey,
                    nodeInstance.Status.StorageRadius),
                CommonConsts.BeehiveV04JsonSerializerOptions);
        }

        public async Task<IResult> GetBeeNodesAsync()
        {
            var nodeDtos = new List<BeeNodeDto>();
        
            var nodes = await beehiveDbContext.BeeNodes.QueryElementsAsync(elements =>
                elements.ToListAsync());

            foreach (var node in nodes)
            {
                var nodeInstance = await beeNodeLiveManager.GetBeeNodeLiveInstanceAsync(node.Id);
                nodeDtos.Add(new BeeNodeDto(
                    node.Id,
                    nodeInstance.Status.ConnectedPeers,
                    node.ConnectionString,
                    nodeInstance.Status.Errors,
                    nodeInstance.Status.Addresses?.Ethereum,
                    nodeInstance.Status.HeartbeatTimeStamp,
                    nodeInstance.Status.IsAlive,
                    node.IsBatchCreationEnabled,
                    nodeInstance.Status.IsIsolated,
                    nodeInstance.Status.IsReachable,
                    nodeInstance.Status.IsWarmingUp,
                    nodeInstance.Status.Addresses?.Overlay,
                    nodeInstance.Status.Addresses?.PssPublicKey,
                    nodeInstance.Status.Addresses?.PublicKey,
                    nodeInstance.Status.StorageRadius));
            }

            return Results.Json(
                nodeDtos,
                CommonConsts.BeehiveV04JsonSerializerOptions);
        }

        public async Task<IResult> GetChunksMigrationsAsync(int page, int take, CancellationToken cancellationToken)
        {
            var migrations = await chunksMigrationService.GetMigrationsAsync(page, take, cancellationToken);

            return Results.Json(
                migrations.Select(m => new ChunksMigrationDto(m)),
                CommonConsts.BeehiveV04JsonSerializerOptions);
        }

        public async Task<IResult> GetNodeNotImportedPinsAsync(string id)
        {
            ArgumentNullException.ThrowIfNull(id);

            var snapshot = await nodePinsImportService.GetPinsSnapshotAsync(id);

            return Results.Json(
                snapshot.NotImported,
                CommonConsts.BeehiveV04JsonSerializerOptions);
        }

        public async Task<IResult> GetNodePinImportsAsync(string id, string importId, bool failedOnly, int page, int take)
        {
            var records = await nodePinsImportService.GetPinImportsAsync(
                id,
                importId,
                failedOnly ? NodePinImportOutcome.Failed : null,
                page,
                take);

            // What the node holds right now, when it can be asked.
            var pinnedOnNode = await TryGetPinnedOnNodeAsync(id);

            return Results.Json(
                records.Select(r => BuildNodePinImportDto(r, pinnedOnNode?.Contains(r.Reference))),
                CommonConsts.BeehiveV04JsonSerializerOptions);
        }

        public async Task<IResult> GetNodePinsImportsAsync(string id, int page, int take)
        {
            ArgumentNullException.ThrowIfNull(id);

            var imports = await nodePinsImportService.GetImportsAsync(page, take, id);

            return Results.Json(
                imports.Select(BuildNodePinsImportDto),
                CommonConsts.BeehiveV04JsonSerializerOptions);
        }

        public async Task<IResult> GetNodesPinsImportsAsync(int page, int take)
        {
            var imports = await nodePinsImportService.GetImportsAsync(page, take);

            return Results.Json(
                imports.Select(BuildNodePinsImportDto),
                CommonConsts.BeehiveV04JsonSerializerOptions);
        }

        public async Task<IResult> GetPinsCheckAsync(string id, CancellationToken cancellationToken)
        {
            var check = await pinsCheckService.GetCheckAsync(id, cancellationToken);

            return Results.Json(
                new PinsCheckDto(check),
                CommonConsts.BeehiveV04JsonSerializerOptions);
        }

        public async Task<IResult> GetPinsCheckPinsAsync(string id, PinCheckOutcome? outcome, int page, int take, CancellationToken cancellationToken)
        {
            var records = await pinsCheckService.GetPinChecksAsync(id, outcome, page, take, cancellationToken);

            return Results.Json(
                records.Select(r => new PinCheckDto(r)),
                CommonConsts.BeehiveV04JsonSerializerOptions);
        }

        public async Task<IResult> GetPinsChecksAsync(int page, int take, CancellationToken cancellationToken)
        {
            var checks = await pinsCheckService.GetChecksAsync(page, take, cancellationToken);

            return Results.Json(
                checks.Select(c => new PinsCheckDto(c)),
                CommonConsts.BeehiveV04JsonSerializerOptions);
        }

        public async Task<IResult> RemoveBeeNodeAsync(string id)
        {
            ArgumentNullException.ThrowIfNull(id);

            await beeNodeService.RemoveNodeAsync(id);

            return Results.Ok();
        }

        public async Task<IResult> StartChunksMigrationAsync(CancellationToken cancellationToken)
        {
            var migration = await chunksMigrationService.StartMigrationAsync(cancellationToken);

            return Results.Json(
                new ChunksMigrationDto(migration),
                CommonConsts.BeehiveV04JsonSerializerOptions,
                statusCode: StatusCodes.Status202Accepted);
        }

        public async Task<IResult> StartNodePinsImportAsync(string id, bool unpin, NodePinsImportInput? importInput)
        {
            ArgumentNullException.ThrowIfNull(id);

            var node = await beeNodeLiveManager.GetBeeNodeLiveInstanceAsync(id); //not found when not registered
            var references = (importInput?.References ?? []).Select(r => new SwarmReference(r)).ToArray(); //400 on a bad one
            var import = await nodePinsImportService.StartImportAsync(node.Id, unpin, references);

            return Results.Json(
                BuildNodePinsImportDto(import),
                CommonConsts.BeehiveV04JsonSerializerOptions,
                statusCode: StatusCodes.Status202Accepted);
        }

        public async Task<IResult> StartPinsCheckAsync(ChunkPinState[]? pinStates, PinsCheckInput? checkInput, CancellationToken cancellationToken)
        {
            var references = (checkInput?.References ?? []).Select(r => new SwarmReference(r)).ToArray(); //400 on a bad one
            var check = await pinsCheckService.StartCheckAsync(pinStates, references, cancellationToken);

            return Results.Json(
                new PinsCheckDto(check),
                CommonConsts.BeehiveV04JsonSerializerOptions,
                statusCode: StatusCodes.Status202Accepted);
        }

        public async Task<IResult> StopChunksMigrationAsync(string id, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(id);

            var migration = await chunksMigrationService.StopMigrationAsync(id, cancellationToken);

            return Results.Json(
                new ChunksMigrationDto(migration),
                CommonConsts.BeehiveV04JsonSerializerOptions);
        }

        public async Task<IResult> StopPinsCheckAsync(string id, CancellationToken cancellationToken)
        {
            var check = await pinsCheckService.StopCheckAsync(id, cancellationToken);

            return Results.Json(
                new PinsCheckDto(check),
                CommonConsts.BeehiveV04JsonSerializerOptions);
        }

        public async Task<IResult> UpdateBeeNodeAsync(string id, BeeNodeInput nodeInput)
        {
            ArgumentNullException.ThrowIfNull(id);
            ArgumentNullException.ThrowIfNull(nodeInput);

            await beeNodeService.UpdateNodeAsync(
                id,
                new Uri(nodeInput.ConnectionString, UriKind.Absolute),
                nodeInput.EnableBatchCreation);

            return Results.Ok();
        }

        // Helpers.
        private static NodePinImportDto BuildNodePinImportDto(NodePinImport record, bool? isOnNode) =>
            new(record.CreationDateTime,
                record.FailureReason,
                record.Id,
                record.Import.Id,
                record.InvalidChunks,
                isOnNode,
                record.MissingChunks,
                record.NodeId,
                record.Outcome,
                record.PinnedChunks,
                record.Reference,
                record.UnpinFailureReason,
                record.UnpinnedByImport);

        /// <summary>
        /// The contents pinned on a node right now: null when the node is not alive, or didn't answer
        /// </summary>
        private async Task<HashSet<SwarmReference>?> TryGetPinnedOnNodeAsync(string nodeId)
        {
            var node = await beeNodeLiveManager.GetBeeNodeLiveInstanceAsync(nodeId);
            if (!node.Status.IsAlive)
                return null;

            try
            {
                return [.. await node.Client.GetAllPinsAsync()];
            }
            catch (Exception e) when (e.IsBeeNodeCallFailure())
            {
                return null;
            }
        }

        private static NodePinsImportDto BuildNodePinsImportDto(NodePinsImport import) =>
            new(import.CompletedDateTime,
                import.CreationDateTime,
                import.FailureReason,
                import.FailedPins,
                import.Id,
                import.ImportedPins,
                import.JobId,
                import.NodeId,
                import.RequestedReferences,
                import.SkippedPins,
                import.StartedDateTime,
                import.State,
                import.TotalPins,
                import.UnpinImported,
                import.UnpinnedPins);
    }
}