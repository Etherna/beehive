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

using Etherna.Beehive.Domain.Exceptions;
using Etherna.Beehive.Domain.Models;
using Etherna.Beehive.Persistence;
using Etherna.Beehive.Services.Domain;
using Etherna.Beehive.Services.Extensions;
using Etherna.Beehive.Services.Utilities;
using Etherna.Beehive.Services.Utilities.Models;
using Etherna.MongoDB.Driver.Linq;
using Etherna.Scrinium.Core.Exceptions;
using Etherna.SwarmSdk.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Etherna.Beehive.Pages.Admin
{
    public class PinsModel(
        IBeehiveDbContext dbContext,
        IBeeNodeLiveManager beeNodeLiveManager,
        INodePinsImportService nodePinsImportService,
        IPinsCheckService pinsCheckService,
        IPinService pinService)
        : PageModel
    {
        // Consts.
        public const int MaxListedChecks = 10;
        public const int MaxListedImports = 10;
        public const int PageSize = 50;

        // Properties.
        /// <summary>
        /// The nodes an incomplete content can be imported from: the alive ones
        /// </summary>
        public IReadOnlyList<string> AliveNodeIds { get; private set; } = [];

        /// <summary>
        /// The run of the pins check whose records are listed in place of the pins: null when the pins are listed
        /// </summary>
        public PinsCheck? Check { get; private set; }

        /// <summary>
        /// The id of the run whose records are listed in place of the pins: none to list the pins
        /// </summary>
        [BindProperty(SupportsGet = true)]
        public string? CheckId { get; set; }

        /// <summary>
        /// A page of the records of the run, newest first
        /// </summary>
        public IReadOnlyList<PinCheck> CheckRecords { get; private set; } = [];

        /// <summary>
        /// The newest runs of the pins check, the running or last one first
        /// </summary>
        public IReadOnlyList<PinsCheck> Checks { get; private set; } = [];

        [BindProperty(SupportsGet = true)]
        public PinsFilter Filter { get; set; }

        public bool HasNextPage { get; private set; }

        /// <summary>
        /// The import of the pins of a node whose records are listed in place of the pins: null when they are not
        /// </summary>
        public NodePinsImport? Import { get; private set; }

        /// <summary>
        /// The id of the import whose records are listed in place of the pins: none to list the pins
        /// </summary>
        [BindProperty(SupportsGet = true)]
        public string? ImportId { get; set; }

        /// <summary>
        /// The outcome of the listed records of the import: none for every record
        /// </summary>
        [BindProperty(SupportsGet = true)]
        public NodePinImportOutcome? ImportOutcome { get; set; }

        /// <summary>
        /// A page of the records of the import, newest first
        /// </summary>
        public IReadOnlyList<NodePinImport> ImportRecords { get; private set; } = [];

        /// <summary>
        /// The newest imports of the pins of every node, newest first
        /// </summary>
        public IReadOnlyList<NodePinsImport> Imports { get; private set; } = [];

        /// <summary>
        /// The newest import that pinned each listed reference, for the ones an import pinned
        /// </summary>
        public IReadOnlyDictionary<SwarmReference, NodePinImport> ImportsByReference { get; private set; } =
            new Dictionary<SwarmReference, NodePinImport>();

        /// <summary>
        /// Why nothing is listed: a searched reference that is not one, a run, an import or a node that is not
        /// there, a node that can't be asked
        /// </summary>
        public string? ListError { get; private set; }

        [TempData]
        public string? Message { get; set; }

        /// <summary>
        /// A page of the contents pinned on the node: all of them, or the ones beehive doesn't hold in full
        /// </summary>
        public IReadOnlyList<SwarmReference> NodeContents { get; private set; } = [];

        /// <summary>
        /// The id of the node whose pinned contents are listed in place of the pins: none to list the pins
        /// </summary>
        [BindProperty(SupportsGet = true)]
        public string? NodeId { get; set; }

        /// <summary>
        /// The registered nodes
        /// </summary>
        public IReadOnlyList<BeeNodeLiveInstance> Nodes { get; private set; } = [];

        /// <summary>
        /// What the node holds right now: null when its contents are not listed, or when it could not be asked
        /// </summary>
        public NodePinsSnapshot? NodeSnapshot { get; private set; }

        /// <summary>
        /// Whether the contents of the node listed are only the ones beehive doesn't hold in full, or all of them
        /// </summary>
        [BindProperty(SupportsGet = true)]
        public bool NotImportedOnly { get; set; }

        /// <summary>
        /// The outcome of the listed records of the run: none for every record
        /// </summary>
        [BindProperty(SupportsGet = true)]
        public PinCheckOutcome? Outcome { get; set; }

        /// <summary>
        /// The page of the list shown: of the pins, or of the records of the run
        /// </summary>
        [BindProperty(SupportsGet = true)]
        public int PageIndex { get; set; }

        /// <summary>
        /// The pins shown as they are now: a page of them, or the ones of the listed contents (of the records of a
        /// run or of an import, or on a node)
        /// </summary>
        public IReadOnlyList<ChunkPin> Pins { get; private set; } = [];

        /// <summary>
        /// The searched reference: when given, every pin of it is listed, whatever the filter
        /// </summary>
        [BindProperty(SupportsGet = true)]
        public string? Reference { get; set; }

        // Methods.
        /// <summary>
        /// The records a run holds of an outcome, or all of them: a run counts its pins by the outcome of their
        /// record
        /// </summary>
        public static long CountRecords(PinsCheck check, PinCheckOutcome? outcome)
        {
            ArgumentNullException.ThrowIfNull(check);

            return outcome switch
            {
                PinCheckOutcome.Complete => check.CompletePins,
                PinCheckOutcome.Failed => check.FailedPins,
                PinCheckOutcome.Incomplete => check.IncompletePins,
                PinCheckOutcome.Invalid => check.InvalidPins,
                _ => check.CheckedPins
            };
        }

        /// <summary>
        /// The records an import holds of an outcome, or all of them: an import counts its pins by the outcome of
        /// their record
        /// </summary>
        public static long CountRecords(NodePinsImport import, NodePinImportOutcome? outcome)
        {
            ArgumentNullException.ThrowIfNull(import);

            return outcome switch
            {
                NodePinImportOutcome.AlreadyPinned => import.SkippedPins,
                NodePinImportOutcome.Failed => import.FailedPins,
                NodePinImportOutcome.Imported => import.ImportedPins,
                _ => import.ImportedPins + import.SkippedPins + import.FailedPins
            };
        }

        /// <summary>
        /// What a run checks, in words: every pin, the pins of some states, or the contents it was asked for
        /// </summary>
        public static string DescribeCheckedPins(PinsCheck check)
        {
            ArgumentNullException.ThrowIfNull(check);

            var references = check.RequestedReferences.ToArray();
            return references.Length switch
            {
                0 => check.RequestedPinStates.Any() ?
                    $"the pins in state {string.Join(", ", check.RequestedPinStates.Order())}" :
                    "every pin",
                1 => references[0].ToString(),
                _ => $"{references.Length} contents"
            };
        }

        /// <summary>
        /// What an import takes, in words: every pin of the node, or the contents it was asked for
        /// </summary>
        public static string DescribeImportedPins(NodePinsImport import)
        {
            ArgumentNullException.ThrowIfNull(import);

            var references = import.RequestedReferences.ToArray();
            return references.Length switch
            {
                0 => "every pin of the node",
                1 => references[0].ToString(),
                _ => $"{references.Length} contents"
            };
        }

        public async Task OnGetAsync()
        {
            var cancellationToken = HttpContext.RequestAborted;
            var pageIndex = Math.Max(PageIndex, 0);

            Nodes = [.. beeNodeLiveManager.AllNodes.OrderBy(n => n.Id, StringComparer.Ordinal)];
            AliveNodeIds = [.. Nodes.Where(n => n.Status.IsAlive).Select(n => n.Id)];
            Checks = await pinsCheckService.GetChecksAsync(0, MaxListedChecks, cancellationToken);
            Imports = await nodePinsImportService.GetImportsAsync(0, MaxListedImports);

            // The records of a run, in place of the pins.
            if (!string.IsNullOrWhiteSpace(CheckId))
            {
                try
                {
                    Check = await pinsCheckService.GetCheckAsync(CheckId, cancellationToken);
                }
                catch (Exception e) when (e is FormatException or ScriniumEntityNotFoundException) //an id that is not one identifies no run
                {
                    ListError = $"Run {CheckId} of the pins check not found";
                    return;
                }

                // A page of records, newest first. Whether another one follows is read from the run, which counts
                // its records by outcome.
                CheckRecords = await pinsCheckService.GetPinChecksAsync(Check.Id, Outcome, pageIndex, PageSize, cancellationToken);
                HasNextPage = (pageIndex + 1L) * PageSize < CountRecords(Check, Outcome);

                // The pins of the checked contents: the actions of a record act on them.
                Pins = await GetPinsOfContentsAsync(CheckRecords.Select(r => r.Reference));

                return;
            }

            // The records of an import, in place of the pins.
            if (!string.IsNullOrWhiteSpace(ImportId))
            {
                try
                {
                    Import = await nodePinsImportService.GetImportAsync(ImportId);
                }
                catch (Exception e) when (e is FormatException or ScriniumEntityNotFoundException) //an id that is not one identifies no import
                {
                    ListError = $"Import {ImportId} not found";
                    return;
                }

                // A page of records, newest first, and whether another one follows, read on the records: an import
                // started again by its job counts its pins from zero, and the records written before stay.
                var records = await nodePinsImportService.GetPinImportsAsync(Import.NodeId, Import.Id, ImportOutcome, pageIndex, PageSize + 1);
                HasNextPage = records.Count > PageSize;
                ImportRecords = [.. records.Take(PageSize)];

                // The pins of the imported contents: the actions of a record act on them.
                Pins = await GetPinsOfContentsAsync(ImportRecords.Select(r => r.Reference));

                return;
            }

            // The contents pinned on a node, all of them or the ones beehive doesn't hold in full, in place of the
            // pins. The node is asked for them here only: it answers every content it pins.
            if (!string.IsNullOrWhiteSpace(NodeId))
            {
                var node = Nodes.FirstOrDefault(n => n.Id == NodeId);
                if (node is null)
                {
                    ListError = $"Node {NodeId} not found";
                    return;
                }
                if (node.Status.NotAliveReason is { } notAliveReason)
                {
                    ListError = $"Node {NodeId} is not alive, it is not asked for its pins: {notAliveReason}";
                    return;
                }

                try
                {
                    NodeSnapshot = await nodePinsImportService.GetPinsSnapshotAsync(NodeId);
                }
                catch (Exception e) when (e.IsBeeNodeCallFailure())
                {
                    ListError = $"Node {NodeId} could not be asked for its pins: {e.GetBeeNodeFailureReason()}";
                    return;
                }

                // A page of them, in the order the node answers, and their pins: the actions on a content act on them.
                var contents = NotImportedOnly ? NodeSnapshot.NotImported : NodeSnapshot.PinnedOnNode;
                NodeContents = [.. contents.Skip(pageIndex * PageSize).Take(PageSize)];
                HasNextPage = (pageIndex + 1L) * PageSize < contents.Count;
                Pins = await GetPinsOfContentsAsync(NodeContents);

                return;
            }

            SwarmReference? searchedReference = null;
            if (!string.IsNullOrWhiteSpace(Reference))
            {
                try
                {
                    searchedReference = new SwarmReference(Reference.Trim());
                }
                catch (ArgumentException e)
                {
                    ListError = $"The searched reference is not valid: {e.Message}";
                    return;
                }
            }

            // A page of pins, newest first, and whether another one follows. The state of a pin is computed
            // (ChunkPin.State): the db is asked for it on the members it is read from.
            var filter = Filter;
            var pins = await dbContext.ChunkPins.QueryElementsAsync(elements =>
            {
                IQueryable<ChunkPin> listedPins = searchedReference.HasValue ?
                    elements.Where(p => p.Reference == searchedReference.Value) :
                    filter switch
                    {
                        PinsFilter.Incomplete => elements.Where(p => p.Reference.HasValue && p.IsProcessed && p.MissingChunks.Any()),
                        PinsFilter.Succeeded => elements.Where(p => p.Reference.HasValue && p.IsProcessed && !p.MissingChunks.Any()),
                        PinsFilter.Unprocessed => elements.Where(p => p.Reference.HasValue && !p.IsProcessed),
                        PinsFilter.WithoutReference => elements.Where(p => !p.Reference.HasValue),
                        _ => elements.Where(p => p.Reference.HasValue)
                    };
                return listedPins
                    .OrderByDescending(p => p.CreationDateTime)
                    .Skip(pageIndex * PageSize)
                    .Take(PageSize + 1)
                    .ToListAsync(cancellationToken);
            });
            HasNextPage = pins.Count > PageSize;
            Pins = [.. pins.Take(PageSize)];

            // The imports that pinned the listed contents.
            var references = Pins.Where(p => p.Reference.HasValue).Select(p => p.Reference!.Value).Distinct().ToArray();
            if (references.Length > 0)
            {
                var imports = await dbContext.NodePinImports.QueryElementsAsync(elements =>
                    elements.Where(r => references.Contains(r.Reference) && r.FailureReason == null && !r.WasAlreadyPinned)
                        .OrderByDescending(r => r.CreationDateTime)
                        .ToListAsync(cancellationToken));
                ImportsByReference = imports.GroupBy(r => r.Reference).ToDictionary(g => g.Key, g => g.First());
            }
        }

        public async Task<IActionResult> OnPostCleanupChecksAsync(bool? failed)
        {
            var deletedChecks = await pinsCheckService.DeleteChecksAsync(failed, HttpContext.RequestAborted);
            Message = $"{deletedChecks} {(failed switch { true => "failed", false => "completed or stopped", null => "ended" })} runs of the pins check deleted, with their records";

            // Back to the pins when the records of a run were listed: the run may be gone with them.
            return string.IsNullOrWhiteSpace(CheckId) ? RedirectToList() : RedirectToPage();
        }

        public async Task<IActionResult> OnPostDeleteAsync(string pinId)
        {
            ArgumentNullException.ThrowIfNull(pinId);

            try
            {
                Message = await pinService.TryDeletePinByIdAsync(pinId) ?
                    $"Pin {pinId} deleted" :
                    $"Pin {pinId} not found";
            }
            catch (FormatException) //an id that is not one identifies no pin
            {
                Message = $"Pin {pinId} not found";
            }
            catch (InvalidOperationException) //a pin without reference, not expired
            {
                Message = $"Pin {pinId} was not deleted: it has no reference yet, its upload may still be running";
            }
            catch (ResourceLockException)
            {
                Message = $"Pin {pinId} was not deleted: it is locked by another operation";
            }

            return RedirectToList();
        }

        public async Task<IActionResult> OnPostCleanupImportsAsync(string cleanupNodeId, bool? failed)
        {
            ArgumentNullException.ThrowIfNull(cleanupNodeId);

            var deletedImports = await nodePinsImportService.DeleteImportsAsync(cleanupNodeId, failed);
            Message = $"Node {cleanupNodeId}: {deletedImports} {(failed switch { true => "failed", false => "completed", null => "finished" })} imports deleted, with their records";

            // Back to the pins when the records of an import were listed: the import may be gone with them.
            return string.IsNullOrWhiteSpace(ImportId) ? RedirectToList() : RedirectToPage();
        }

        public async Task<IActionResult> OnPostPinAsync(string? newReference)
        {
            try
            {
                var reference = new SwarmReference((newReference ?? "").Trim());
                Message = await pinService.PinAsync(reference, inBackground: true) ?
                    $"{reference} is already pinned" :
                    $"Pinning of {reference} started in background";
            }
            catch (ArgumentException e)
            {
                Message = $"The reference to pin is not valid: {e.Message}";
            }

            return RedirectToList();
        }

        public async Task<IActionResult> OnPostPinAgainAsync(string pinId)
        {
            ArgumentNullException.ThrowIfNull(pinId);

            try
            {
                Message = await pinService.TryEnqueuePinChunksAsync(pinId) ?
                    $"Pinning of pin {pinId} started again in background" :
                    $"Pin {pinId} not found";
            }
            catch (FormatException) //an id that is not one identifies no pin
            {
                Message = $"Pin {pinId} not found";
            }

            return RedirectToList();
        }

        /// <summary>
        /// Start a run of the pins check: on the contents asked for, as the check of a pin does with its own, or
        /// on the pins of the chosen states, every pin when none is chosen
        /// </summary>
        /// <param name="pinStates">The states of the pins to check, when no content is asked for: none for the pins of every state</param>
        /// <param name="references">The contents to check, one per line: none for the pins chosen by their state</param>
        public async Task<IActionResult> OnPostStartCheckAsync(ChunkPinState[]? pinStates, string? references)
        {
            try
            {
                var requestedReferences = (references ?? "")
                    .Split(['\n', '\r', ' ', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(r => new SwarmReference(r))
                    .ToArray();

                var check = await pinsCheckService.StartCheckAsync(pinStates, requestedReferences, HttpContext.RequestAborted);
                Message = $"Check of {DescribeCheckedPins(check)} started in background: run {check.Id}, job {check.JobId}";
            }
            catch (Exception e) when (e is ArgumentException or DeprecatedChunksNotMigratedException) //a reference that is not one, states together with references
            {
                Message = $"The check was not started: {e.Message}";
            }
            catch (ResourceLockException)
            {
                Message = "The check was not started: another check of the pins is running";
            }

            return RedirectToList();
        }

        /// <summary>
        /// Start an import of the pins of a node: of the contents asked for, as the import of a pin does with its
        /// own, or of every pin of the node when none is
        /// </summary>
        /// <param name="fromNodeId">The node whose pins to import</param>
        /// <param name="unpin">Whether the node unpins a content once beehive holds it in full</param>
        /// <param name="references">The contents to import, one per line: none for every pin of the node</param>
        public async Task<IActionResult> OnPostStartImportAsync(string fromNodeId, bool unpin, string? references)
        {
            ArgumentNullException.ThrowIfNull(fromNodeId);

            try
            {
                var requestedReferences = (references ?? "")
                    .Split(['\n', '\r', ' ', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(r => new SwarmReference(r))
                    .ToArray();

                var import = await nodePinsImportService.StartImportAsync(fromNodeId, unpin, requestedReferences);
                Message = $"Import of {DescribeImportedPins(import)} from node {fromNodeId} started in background" +
                    $"{(unpin ? ", unpinning them on the node" : "")}: import {import.Id}, job {import.JobId}";
            }
            catch (Exception e) when (e is ArgumentException or DeprecatedChunksNotMigratedException) //a reference that is not one
            {
                Message = $"The import from node {fromNodeId} was not started: {e.Message}";
            }
            catch (ResourceLockException)
            {
                Message = $"The import from node {fromNodeId} was not started: an import of the node is still running";
            }

            return RedirectToList();
        }

        public async Task<IActionResult> OnPostStopCheckAsync(string checkToStopId)
        {
            ArgumentNullException.ThrowIfNull(checkToStopId);

            try
            {
                var check = await pinsCheckService.StopCheckAsync(checkToStopId, HttpContext.RequestAborted);
                Message = check.IsCompleted ?
                    $"Run {check.Id} of the pins check already ended, {check.State}" :
                    $"Run {check.Id} of the pins check: stop asked, it stops at the end of the pin it is checking";
            }
            catch (Exception e) when (e is FormatException or ScriniumEntityNotFoundException) //an id that is not one identifies no run
            {
                Message = $"Run {checkToStopId} of the pins check not found";
            }

            return RedirectToList();
        }

        // Helpers.
        /// <summary>
        /// The pins of some contents as they are now, oldest first: none when no content is given
        /// </summary>
        private async Task<IReadOnlyList<ChunkPin>> GetPinsOfContentsAsync(IEnumerable<SwarmReference> contents)
        {
            var references = contents.Distinct().ToArray();
            if (references.Length == 0)
                return [];

            return await dbContext.ChunkPins.QueryElementsAsync(elements =>
                elements.Where(p => p.Reference.HasValue && references.Contains(p.Reference!.Value))
                    .OrderBy(p => p.CreationDateTime)
                    .ToListAsync(HttpContext.RequestAborted));
        }

        /// <summary>
        /// Back to the list as it was shown: the pins of the same filter or searched reference, the records of the
        /// same run or import and outcome, or the same contents of the same node, at the same page
        /// </summary>
        private RedirectToPageResult RedirectToList() =>
            RedirectToPage(new { CheckId, Filter, ImportId, ImportOutcome, NodeId, NotImportedOnly, Outcome, PageIndex, Reference });
    }
}
