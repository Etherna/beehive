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
using Etherna.Beehive.Helpers;
using Etherna.Beehive.Persistence;
using Etherna.Beehive.Services.Domain;
using Etherna.Beehive.Services.Utilities;
using Etherna.Beehive.Services.Utilities.Models;
using Etherna.MongoDB.Driver;
using Etherna.Scrinium.Core;
using Etherna.Scrinium.Core.Exceptions;
using Etherna.Scrinium.Core.Repositories;
using Etherna.SwarmSdk;
using Etherna.SwarmSdk.Models;
using Etherna.SwarmSdk.Stores;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Etherna.Beehive.Pages.Admin
{
    public class PinsModelTest
    {
        // Consts.
        private static readonly SwarmHash MissingChunkHash = "bb00000000000000000000000000000000000000000000000000000000000009";

        // Fields.
        private readonly List<PinsCheck> checks = [];
        private readonly List<ChunkPin> chunkPins = [];
        private readonly List<NodePinsImport> imports = [];
        private readonly List<BeeNodeLiveInstance> nodes = [];
        private readonly List<NodePinImport> importRecords = [];
        private readonly Mock<INodePinsImportService> nodePinsImportServiceMock = new();
        private readonly PinsModel page;
        private readonly Mock<IPinsCheckService> pinsCheckServiceMock = new();
        private readonly Mock<IPinService> pinServiceMock = new();

        // Constructor.
        public PinsModelTest()
        {
            // The pins and the records of the imports in memory: the queries of the page run as they are over them.
            var chunkPinsMock = new Mock<IRepository<ChunkPin, string>>();
            chunkPinsMock.Setup(r => r.QueryElementsAsync(
                    It.IsAny<Func<IQueryable<ChunkPin>, Task<List<ChunkPin>>>>(),
                    null))
                .Returns((Func<IQueryable<ChunkPin>, Task<List<ChunkPin>>> query, AggregateOptions? _) =>
                    query(InMemoryQueryable.Of(chunkPins)));
            var importRecordsMock = new Mock<IRepository<NodePinImport, string>>();
            importRecordsMock.Setup(r => r.QueryElementsAsync(
                    It.IsAny<Func<IQueryable<NodePinImport>, Task<List<NodePinImport>>>>(),
                    null))
                .Returns((Func<IQueryable<NodePinImport>, Task<List<NodePinImport>>> query, AggregateOptions? _) =>
                    query(InMemoryQueryable.Of(importRecords)));
            var dbContextMock = new Mock<IBeehiveDbContext>();
            dbContextMock.Setup(c => c.ChunkPins).Returns(chunkPinsMock.Object);
            dbContextMock.Setup(c => c.NodePinImports).Returns(importRecordsMock.Object);

            var beeNodeLiveManagerMock = new Mock<IBeeNodeLiveManager>();
            beeNodeLiveManagerMock.Setup(m => m.AllNodes).Returns(() => nodes);

            pinsCheckServiceMock.Setup(s => s.GetChecksAsync(0, PinsModel.MaxListedChecks, It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => checks);
            nodePinsImportServiceMock.Setup(s => s.GetImportsAsync(0, PinsModel.MaxListedImports, null))
                .ReturnsAsync(() => imports);

            page = new PinsModel(
                dbContextMock.Object,
                beeNodeLiveManagerMock.Object,
                nodePinsImportServiceMock.Object,
                pinsCheckServiceMock.Object,
                pinServiceMock.Object)
            {
                PageContext = new PageContext { HttpContext = new DefaultHttpContext() }
            };
        }

        // Tests.

        [Theory]
        [InlineData(null, "3 ended runs")]
        [InlineData(false, "3 completed or stopped runs")]
        [InlineData(true, "3 failed runs")]
        public async Task CleanupChecksDeletesTheEndedRunsOfTheAskedKind(bool? failed, string expectedMessage)
        {
            // Setup.
            pinsCheckServiceMock.Setup(s => s.DeleteChecksAsync(failed, It.IsAny<CancellationToken>())).ReturnsAsync(3);
            page.Filter = PinsFilter.Incomplete;
            page.PageIndex = 2;

            // Action.
            var result = await page.OnPostCleanupChecksAsync(failed);

            // Assert.
            pinsCheckServiceMock.Verify(s => s.DeleteChecksAsync(failed, It.IsAny<CancellationToken>()), Times.Once);
            Assert.Contains(expectedMessage, page.Message, StringComparison.Ordinal);
            var redirect = Assert.IsType<RedirectToPageResult>(result);
            Assert.Equal(PinsFilter.Incomplete, redirect.RouteValues!["Filter"]);
            Assert.Equal(2, redirect.RouteValues["PageIndex"]);
        }

        [Fact]
        public async Task CleanupChecksGoesBackToThePinsFromTheRecordsOfARun()
        {
            // Setup.
            page.CheckId = "check-1"; //the run may be gone with its records
            page.Outcome = PinCheckOutcome.Incomplete;
            page.PageIndex = 2;

            // Action.
            var result = await page.OnPostCleanupChecksAsync(null);

            // Assert.
            Assert.Null(Assert.IsType<RedirectToPageResult>(result).RouteValues);
        }

        [Theory]
        [InlineData(null, 10)]
        [InlineData(PinCheckOutcome.Complete, 4)]
        [InlineData(PinCheckOutcome.Incomplete, 3)]
        [InlineData(PinCheckOutcome.Invalid, 2)]
        [InlineData(PinCheckOutcome.Failed, 1)]
        public void CountsTheRecordsOfARunByTheirOutcome(PinCheckOutcome? outcome, long expectedRecords)
        {
            // Setup.
            var check = new PinsCheck();
            check.Start(20, [
                .. Enumerable.Repeat(PinCheckOutcome.Complete, 4),
                .. Enumerable.Repeat(PinCheckOutcome.Incomplete, 3),
                .. Enumerable.Repeat(PinCheckOutcome.Invalid, 2),
                PinCheckOutcome.Failed]);

            // Action.
            var records = PinsModel.CountRecords(check, outcome);

            // Assert.
            Assert.Equal(expectedRecords, records);
        }

        [Theory]
        [InlineData("deleted", "Pin pin-1 deleted")]
        [InlineData("unknown", "Pin pin-1 not found")]
        [InlineData("malformed", "Pin pin-1 not found")] //an id that is not one, as the db refuses it
        [InlineData("locked", "locked by another operation")]
        [InlineData("not expired", "Pin pin-1 was not deleted: it has no reference yet, its upload may still be running")]
        public async Task DeleteDeletesThePinOfTheIdAndTellsTheOutcome(string outcome, string expectedMessage)
        {
            // Setup.
            var setup = pinServiceMock.Setup(s => s.TryDeletePinByIdAsync("pin-1"));
            switch (outcome)
            {
                case "malformed": setup.ThrowsAsync(new FormatException("'pin-1' is not a valid 24 digit hex string.")); break;
                case "locked": setup.ThrowsAsync(new ResourceLockException("Pin pin-1 is locked")); break;
                case "not expired": setup.ThrowsAsync(new InvalidOperationException("Pin pin-1 has no reference yet")); break;
                default: setup.ReturnsAsync(outcome == "deleted"); break;
            }

            // Action.
            var result = await page.OnPostDeleteAsync("pin-1");

            // Assert.
            Assert.IsType<RedirectToPageResult>(result);
            Assert.Contains(expectedMessage, page.Message, StringComparison.Ordinal);
        }

        [Theory]
        [InlineData(new ChunkPinState[0], 0, "every pin")]
        [InlineData(new[] { ChunkPinState.Unprocessed, ChunkPinState.Incomplete }, 0, "the pins in state Incomplete, Unprocessed")]
        [InlineData(new ChunkPinState[0], 1, "cc00000000000000000000000000000000000000000000000000000000000001")]
        [InlineData(new ChunkPinState[0], 3, "3 contents")]
        public void DescribesWhatARunChecks(ChunkPinState[] pinStates, int references, string expectedDescription)
        {
            // Setup.
            var check = new PinsCheck(pinStates, Enumerable.Range(1, references).Select(Reference));

            // Action.
            var description = PinsModel.DescribeCheckedPins(check);

            // Assert.
            Assert.Equal(expectedDescription, description);
        }

        [Theory]
        [InlineData(null, "3 finished imports")]
        [InlineData(false, "3 completed imports")]
        [InlineData(true, "3 failed imports")]
        public async Task CleanupImportsDeletesTheFinishedImportsOfTheNodeOfTheAskedKind(bool? failed, string expectedMessage)
        {
            // Setup.
            nodePinsImportServiceMock.Setup(s => s.DeleteImportsAsync("node-1", failed)).ReturnsAsync(3);
            page.NodeId = "node-2";
            page.NotImportedOnly = true;
            page.PageIndex = 2;

            // Action.
            var result = await page.OnPostCleanupImportsAsync("node-1", failed);

            // Assert.
            nodePinsImportServiceMock.Verify(s => s.DeleteImportsAsync("node-1", failed), Times.Once);
            Assert.Contains($"Node node-1: {expectedMessage} deleted", page.Message, StringComparison.Ordinal);
            var redirect = Assert.IsType<RedirectToPageResult>(result);
            Assert.Equal("node-2", redirect.RouteValues!["NodeId"]);
            Assert.Equal(true, redirect.RouteValues["NotImportedOnly"]);
            Assert.Equal(2, redirect.RouteValues["PageIndex"]);
        }

        [Fact]
        public async Task CleanupImportsGoesBackToThePinsFromTheRecordsOfAnImport()
        {
            // Setup.
            page.ImportId = "import-1"; //the import may be gone with its records
            page.ImportOutcome = NodePinImportOutcome.Failed;
            page.PageIndex = 2;

            // Action.
            var result = await page.OnPostCleanupImportsAsync("node-1", null);

            // Assert.
            Assert.Null(Assert.IsType<RedirectToPageResult>(result).RouteValues);
        }

        [Theory]
        [InlineData(null, 10)]
        [InlineData(NodePinImportOutcome.Imported, 5)]
        [InlineData(NodePinImportOutcome.AlreadyPinned, 3)]
        [InlineData(NodePinImportOutcome.Failed, 2)]
        public void CountsTheRecordsOfAnImportByTheirOutcome(NodePinImportOutcome? outcome, long expectedRecords)
        {
            // Setup.
            var import = new NodePinsImport("node-1", true);
            import.Start();
            for (var i = 0; i < 5; i++)
                import.PinImported();
            for (var i = 0; i < 3; i++)
                import.PinSkipped();
            for (var i = 0; i < 2; i++)
                import.PinFailed();
            import.PinUnpinned(); //an unpinned pin was imported or skipped too: no record of its own

            // Action.
            var records = PinsModel.CountRecords(import, outcome);

            // Assert.
            Assert.Equal(expectedRecords, records);
        }

        [Theory]
        [InlineData(0, "every pin of the node")]
        [InlineData(1, "cc00000000000000000000000000000000000000000000000000000000000001")]
        [InlineData(3, "3 contents")]
        public void DescribesWhatAnImportTakes(int references, string expectedDescription)
        {
            // Setup.
            var import = new NodePinsImport("node-1", false, Enumerable.Range(1, references).Select(Reference));

            // Action.
            var description = PinsModel.DescribeImportedPins(import);

            // Assert.
            Assert.Equal(expectedDescription, description);
        }

        [Theory]
        [InlineData(false)] //an import that is not there
        [InlineData(true)] //an id that is not one, as the db refuses it
        public async Task ListsAnImportThatIsNotThereAsAnErrorWithNoRecordsAndNoPins(bool malformedId)
        {
            // Setup.
            AddPin(1, Reference(1), ChunkPinState.Succeeded);
            nodePinsImportServiceMock.Setup(s => s.GetImportAsync("import-1"))
                .ThrowsAsync(malformedId ?
                    new FormatException("'import-1' is not a valid 24 digit hex string.") :
                    new ScriniumEntityNotFoundException("Can't find key import-1"));
            page.ImportId = "import-1";

            // Action.
            await page.OnGetAsync();

            // Assert.
            Assert.Contains("Import import-1 not found", page.ListError, StringComparison.Ordinal);
            Assert.Null(page.Import);
            Assert.Empty(page.ImportRecords);
            Assert.Empty(page.Pins);
        }

        [Theory]
        [InlineData(PinsModel.PageSize + 1, true)]
        [InlineData(PinsModel.PageSize, false)] //one page, full
        public async Task ListsOnePageOfRecordsOfAnImportAndTellsWhetherAnotherOneFollows(int readRecords, bool expectedHasNextPage)
        {
            // Setup.
            //the records are read one more than a page: the counters of an import started again don't tell the pages
            var import = AddImport("import-1", "node-1");
            var records = Enumerable.Range(1, readRecords)
                .Select(seed => NewImportRecord(import, seed, r => r.SetImported(3)))
                .ToArray();
            nodePinsImportServiceMock.Setup(s => s.GetPinImportsAsync(
                    "node-1", "import-1", NodePinImportOutcome.Imported, 2, PinsModel.PageSize + 1))
                .ReturnsAsync(records);
            page.ImportId = "import-1";
            page.ImportOutcome = NodePinImportOutcome.Imported;
            page.PageIndex = 2;

            // Action.
            await page.OnGetAsync();

            // Assert.
            Assert.Same(import, page.Import);
            Assert.Equal(records.Take(PinsModel.PageSize), page.ImportRecords);
            Assert.Equal(expectedHasNextPage, page.HasNextPage);
        }

        [Fact]
        public async Task ListsThePinsOfTheContentsOfTheListedImportRecordsAsTheyAreNow()
        {
            // Setup.
            //a content pinned twice, one never pinned, and a pinned one the listed records don't tell of
            var olderPin = AddPin(1, Reference(1), ChunkPinState.Incomplete);
            var newerPin = AddPin(2, Reference(1), ChunkPinState.Succeeded);
            AddPin(3, Reference(3), ChunkPinState.Succeeded);
            var import = AddImport("import-1", "node-1");
            nodePinsImportServiceMock.Setup(s => s.GetPinImportsAsync("node-1", "import-1", null, 0, PinsModel.PageSize + 1))
                .ReturnsAsync([NewImportRecord(import, 2, r => r.SetFailed("1 chunks missing on the node")), NewImportRecord(import, 1, r => r.SetImported(3))]);
            page.ImportId = "import-1";

            // Action.
            await page.OnGetAsync();

            // Assert.
            Assert.Equal([olderPin, newerPin], page.Pins);
        }

        [Theory]
        [InlineData(false)] //every content: one more than a page
        [InlineData(true)] //the ones beehive doesn't hold in full: one page, full
        public async Task ListsTheContentsPinnedOnANodeOnePageAtATime(bool notImportedOnly)
        {
            // Setup.
            //the node pins first a content beehive holds in full, then a page of contents it doesn't; beehive pins
            //the first of them, incomplete
            nodes.Add(HandlerTestEnvironment.NewAliveNode(new MemoryChunkStore()));
            var notImported = Enumerable.Range(1, PinsModel.PageSize).Select(Reference).ToArray();
            SwarmReference[] pinnedOnNode = [Reference(999), .. notImported];
            nodePinsImportServiceMock.Setup(s => s.GetPinsSnapshotAsync("node"))
                .ReturnsAsync(new NodePinsSnapshot(pinnedOnNode, notImported));
            var incompletePin = AddPin(1, Reference(1), ChunkPinState.Incomplete);
            var heldPin = AddPin(2, Reference(999), ChunkPinState.Succeeded);
            page.NodeId = "node";
            page.NotImportedOnly = notImportedOnly;

            // Action.
            await page.OnGetAsync();
            var firstPageContents = page.NodeContents;
            var firstPagePins = page.Pins;
            var firstPageHasNext = page.HasNextPage;
            page.PageIndex = 1;
            await page.OnGetAsync();

            // Assert.
            //in the order the node answers
            var listed = notImportedOnly ? notImported : pinnedOnNode;
            ChunkPin[] firstPageExpectedPins = notImportedOnly ? [incompletePin] : [incompletePin, heldPin];
            Assert.Equal(listed.Take(PinsModel.PageSize), firstPageContents);
            Assert.Equal(firstPageExpectedPins, firstPagePins);
            Assert.Equal(!notImportedOnly, firstPageHasNext);
            Assert.Equal(listed.Skip(PinsModel.PageSize), page.NodeContents);
            Assert.False(page.HasNextPage);
            Assert.Null(page.ListError);
        }

        [Fact]
        public async Task ListsTheNewestImportsAndTheRegisteredNodesBesideThePins()
        {
            // Setup.
            var pin = AddPin(1, Reference(1), ChunkPinState.Succeeded);
            var import = AddImport("import-1", "node-b");
            var deadNode = new BeeNodeLiveInstance("dead", new Mock<ISwarmClient>().Object, true, NullLogger.Instance);
            nodes.Add(deadNode);
            var aliveNode = HandlerTestEnvironment.NewAliveNode(new MemoryChunkStore());
            nodes.Add(aliveNode);

            // Action.
            await page.OnGetAsync();

            // Assert.
            Assert.Equal([import], page.Imports);
            Assert.Equal([deadNode, aliveNode], page.Nodes); //by id
            Assert.Equal([pin], page.Pins);
            Assert.Null(page.Import);
            Assert.Null(page.NodeSnapshot);
            nodePinsImportServiceMock.Verify(s => s.GetPinsSnapshotAsync(It.IsAny<string>()), Times.Never); //asked for its contents only
        }

        [Theory]
        [InlineData("unknown", "Node unknown not found")]
        [InlineData("dead", "Node dead is not alive, it is not asked for its pins")]
        [InlineData("node", "Node node could not be asked for its pins: connection refused")]
        public async Task ReportsANodeWhoseContentsCanNotBeListedAndListsNothing(string nodeId, string expectedError)
        {
            // Setup.
            AddPin(1, Reference(1), ChunkPinState.Succeeded);
            nodes.Add(new BeeNodeLiveInstance("dead", new Mock<ISwarmClient>().Object, true, NullLogger.Instance));
            nodes.Add(HandlerTestEnvironment.NewAliveNode(new MemoryChunkStore()));
            nodePinsImportServiceMock.Setup(s => s.GetPinsSnapshotAsync("node"))
                .ThrowsAsync(new HttpRequestException("connection refused"));
            page.NodeId = nodeId;

            // Action.
            await page.OnGetAsync();

            // Assert.
            Assert.Contains(expectedError, page.ListError, StringComparison.Ordinal);
            Assert.Null(page.NodeSnapshot);
            Assert.Empty(page.NodeContents);
            Assert.Empty(page.Pins);
        }

        [Theory]
        [InlineData(false)] //a run that is not there
        [InlineData(true)] //an id that is not one, as the db refuses it
        public async Task ListsARunThatIsNotThereAsAnErrorWithNoRecordsAndNoPins(bool malformedId)
        {
            // Setup.
            AddPin(1, Reference(1), ChunkPinState.Succeeded);
            pinsCheckServiceMock.Setup(s => s.GetCheckAsync("check-1", It.IsAny<CancellationToken>()))
                .ThrowsAsync(malformedId ?
                    new FormatException("'check-1' is not a valid 24 digit hex string.") :
                    new ScriniumEntityNotFoundException("Can't find key check-1"));
            page.CheckId = "check-1";

            // Action.
            await page.OnGetAsync();

            // Assert.
            Assert.Contains("Run check-1 of the pins check not found", page.ListError, StringComparison.Ordinal);
            Assert.Null(page.Check);
            Assert.Empty(page.CheckRecords);
            Assert.Empty(page.Pins);
        }

        [Fact]
        public async Task ListsEveryPinOfASearchedReferenceWhateverTheFilter()
        {
            // Setup.
            //a content pinned twice, by a pin left incomplete and by a succeeded one, and another content
            var incomplete = AddPin(1, Reference(1), ChunkPinState.Incomplete);
            var succeeded = AddPin(2, Reference(1), ChunkPinState.Succeeded);
            AddPin(3, Reference(2), ChunkPinState.Succeeded);
            page.Filter = PinsFilter.Unprocessed;
            page.Reference = $"  {Reference(1)} ";

            // Action.
            await page.OnGetAsync();

            // Assert.
            Assert.Equal([succeeded, incomplete], page.Pins); //newest first
            Assert.Null(page.ListError);
        }

        [Theory]
        [InlineData(null, 0, true)] //101 records: two pages and one record
        [InlineData(null, 1, true)]
        [InlineData(null, 2, false)]
        [InlineData(PinCheckOutcome.Complete, 0, true)] //51 complete
        [InlineData(PinCheckOutcome.Complete, 1, false)]
        [InlineData(PinCheckOutcome.Incomplete, 0, false)] //50 incomplete: one page, full
        [InlineData(PinCheckOutcome.Invalid, 0, false)] //none
        [InlineData(PinCheckOutcome.Failed, 0, false)]
        public async Task ListsOnePageOfRecordsOfTheAskedOutcomeAndTellsWhetherAnotherOneFollows(
            PinCheckOutcome? outcome,
            int pageIndex,
            bool expectedHasNextPage)
        {
            // Setup.
            //the run counts its records by outcome
            var check = AddCheck("check-1");
            check.Start(200, Enumerable.Repeat(PinCheckOutcome.Complete, 51).Concat(Enumerable.Repeat(PinCheckOutcome.Incomplete, 50)));
            PinCheck[] records = [NewPinCheck(check, 2), NewPinCheck(check, 1)];
            pinsCheckServiceMock.Setup(s => s.GetPinChecksAsync("check-1", outcome, pageIndex, PinsModel.PageSize, It.IsAny<CancellationToken>()))
                .ReturnsAsync(records);
            page.CheckId = "check-1";
            page.Outcome = outcome;
            page.PageIndex = pageIndex;

            // Action.
            await page.OnGetAsync();

            // Assert.
            Assert.Same(check, page.Check);
            Assert.Equal(records, page.CheckRecords);
            Assert.Equal(expectedHasNextPage, page.HasNextPage);
        }

        [Fact]
        public async Task ListsOnePageOfPinsAndTellsWhetherAnotherOneFollows()
        {
            // Setup.
            for (var i = 0; i <= PinsModel.PageSize; i++)
                AddPin(i, Reference(i), ChunkPinState.Succeeded);

            // Action.
            await page.OnGetAsync();
            var firstPagePins = page.Pins;
            var firstPageHasNext = page.HasNextPage;
            page.PageIndex = 1;
            await page.OnGetAsync();

            // Assert.
            Assert.Equal(PinsModel.PageSize, firstPagePins.Count);
            Assert.Equal(Reference(PinsModel.PageSize), firstPagePins[0].Reference); //newest first
            Assert.True(firstPageHasNext);
            Assert.Equal(Reference(0), Assert.Single(page.Pins).Reference); //the oldest pin, alone on the last page
            Assert.False(page.HasNextPage);
        }

        [Fact]
        public async Task ListsTheNewestRunsOfThePinsCheckBesideThePins()
        {
            // Setup.
            var pin = AddPin(1, Reference(1), ChunkPinState.Succeeded);
            var check = AddCheck("check-1");

            // Action.
            await page.OnGetAsync();

            // Assert.
            Assert.Equal([check], page.Checks);
            Assert.Equal([pin], page.Pins);
            Assert.Null(page.Check);
        }

        [Fact]
        public async Task ListsThePinsOfTheContentsOfTheListedRecordsAsTheyAreNow()
        {
            // Setup.
            //a content pinned twice, one never pinned, and a pinned one the listed records don't tell of
            var olderPin = AddPin(1, Reference(1), ChunkPinState.Incomplete);
            var newerPin = AddPin(2, Reference(1), ChunkPinState.Succeeded);
            AddPin(3, Reference(3), ChunkPinState.Succeeded);
            AddImportRecord(1, Reference(1), "node-a", r => r.SetImported(3));
            var check = AddCheck("check-1");
            pinsCheckServiceMock.Setup(s => s.GetPinChecksAsync("check-1", null, 0, PinsModel.PageSize, It.IsAny<CancellationToken>()))
                .ReturnsAsync([NewPinCheck(check, 2), NewPinCheck(check, 1)]);
            page.CheckId = "check-1";
            page.Filter = PinsFilter.Unprocessed; //of the list of the pins, not shown

            // Action.
            await page.OnGetAsync();

            // Assert.
            Assert.Equal([olderPin, newerPin], page.Pins);
            Assert.Empty(page.ImportsByReference);
        }

        [Theory]
        [InlineData(PinsFilter.All, new[] { 3, 2, 1 })]
        [InlineData(PinsFilter.Incomplete, new[] { 2 })]
        [InlineData(PinsFilter.Succeeded, new[] { 1 })]
        [InlineData(PinsFilter.Unprocessed, new[] { 3 })]
        [InlineData(PinsFilter.WithoutReference, new[] { 4 })]
        public async Task ListsThePinsOfTheFilterNewestFirst(PinsFilter filter, int[] expectedSeeds)
        {
            // Setup.
            //a pin per state, and the one an upload left without a reference
            Dictionary<ChunkPin, int> seeds = [];
            seeds[AddPin(1, Reference(1), ChunkPinState.Succeeded)] = 1;
            seeds[AddPin(2, Reference(2), ChunkPinState.Incomplete)] = 2;
            seeds[AddPin(3, Reference(3), ChunkPinState.Unprocessed)] = 3;
            seeds[AddPin(4, null, ChunkPinState.Unprocessed)] = 4;
            page.Filter = filter;

            // Action.
            await page.OnGetAsync();

            // Assert.
            Assert.Equal(expectedSeeds, page.Pins.Select(p => seeds[p]));
            Assert.False(page.HasNextPage);
        }

        [Fact]
        public async Task OffersOnlyTheAliveNodesToImportFrom()
        {
            // Setup.
            nodes.Add(HandlerTestEnvironment.NewAliveNode(new MemoryChunkStore()));
            nodes.Add(new BeeNodeLiveInstance("dead", new Mock<ISwarmClient>().Object, true, NullLogger.Instance));

            // Action.
            await page.OnGetAsync();

            // Assert.
            Assert.Equal(["node"], page.AliveNodeIds);
        }

        [Theory]
        [InlineData("enqueued", "Pinning of pin pin-1 started again in background")]
        [InlineData("unknown", "Pin pin-1 not found")]
        [InlineData("malformed", "Pin pin-1 not found")] //an id that is not one, as the db refuses it
        public async Task PinAgainAsksForThePinningOfThePinOfTheIdAndTellsTheOutcome(string outcome, string expectedMessage)
        {
            // Setup.
            var setup = pinServiceMock.Setup(s => s.TryEnqueuePinChunksAsync("pin-1"));
            if (outcome == "malformed")
                setup.ThrowsAsync(new FormatException("'pin-1' is not a valid 24 digit hex string."));
            else
                setup.ReturnsAsync(outcome == "enqueued");

            // Action.
            var result = await page.OnPostPinAgainAsync("pin-1");

            // Assert.
            Assert.IsType<RedirectToPageResult>(result);
            Assert.Contains(expectedMessage, page.Message, StringComparison.Ordinal);
        }

        [Theory]
        [InlineData(false, "started in background")]
        [InlineData(true, "is already pinned")]
        public async Task PinAsksForThePinningOfTheReferenceInBackground(bool wasAlreadyPinned, string expectedMessage)
        {
            // Setup.
            pinServiceMock.Setup(s => s.PinAsync(Reference(1), true)).ReturnsAsync(wasAlreadyPinned);

            // Action.
            var result = await page.OnPostPinAsync($" {Reference(1)}\n");

            // Assert.
            pinServiceMock.Verify(s => s.PinAsync(Reference(1), true), Times.Once);
            Assert.IsType<RedirectToPageResult>(result);
            Assert.Contains(expectedMessage, page.Message, StringComparison.Ordinal);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("not a reference")]
        public async Task PinRefusesAReferenceThatIsNotOne(string? newReference)
        {
            // Action.
            var result = await page.OnPostPinAsync(newReference);

            // Assert.
            Assert.IsType<RedirectToPageResult>(result);
            Assert.Contains("is not valid", page.Message, StringComparison.Ordinal);
            pinServiceMock.Verify(s => s.PinAsync(It.IsAny<SwarmReference>(), It.IsAny<bool>()), Times.Never);
        }

        [Fact]
        public async Task ReportsASearchedReferenceThatIsNotOneAndListsNothing()
        {
            // Setup.
            AddPin(1, Reference(1), ChunkPinState.Succeeded);
            page.Reference = "not a reference";

            // Action.
            await page.OnGetAsync();

            // Assert.
            Assert.NotNull(page.ListError);
            Assert.Empty(page.Pins);
        }

        [Fact]
        public async Task ShowsTheNewestImportThatPinnedEachListedContent()
        {
            // Setup.
            //a content imported twice, then found already pinned and then failed by later imports; one never imported
            AddPin(1, Reference(1), ChunkPinState.Succeeded);
            AddPin(2, Reference(2), ChunkPinState.Succeeded);
            AddImportRecord(1, Reference(1), "node-a", r => r.SetImported(3));
            var newestImported = AddImportRecord(2, Reference(1), "node-b", r => r.SetImported(3));
            AddImportRecord(3, Reference(1), "node-c", r => r.SetAlreadyPinned(3));
            AddImportRecord(4, Reference(1), "node-d", r => r.SetFailed("1 chunks missing on the node", [MissingChunkHash]));
            AddImportRecord(5, Reference(9), "node-e", r => r.SetImported(3)); //of a content not listed

            // Action.
            await page.OnGetAsync();

            // Assert.
            Assert.Same(newestImported, Assert.Single(page.ImportsByReference).Value);
            Assert.Equal(Reference(1), page.ImportsByReference.Keys.Single());
        }

        [Fact]
        public async Task StartCheckStartsARunOnTheContentsAskedForAndComesBackToTheList()
        {
            // Setup.
            var check = AddCheck("check-1", references: [Reference(1), Reference(2)]);
            pinsCheckServiceMock.Setup(s => s.StartCheckAsync(
                    It.IsAny<IEnumerable<ChunkPinState>?>(),
                    It.IsAny<IEnumerable<SwarmReference>?>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(check);
            page.CheckId = "check-0";
            page.Outcome = PinCheckOutcome.Incomplete;
            page.PageIndex = 2;

            // Action.
            var result = await page.OnPostStartCheckAsync(null, $"{Reference(1)}\r\n  {Reference(2)}, ");

            // Assert.
            //never a run with no reference, which would check every pin
            pinsCheckServiceMock.Verify(
                s => s.StartCheckAsync(
                    null,
                    It.Is<IEnumerable<SwarmReference>?>(r => r != null && r.SequenceEqual(new[] { Reference(1), Reference(2) })),
                    It.IsAny<CancellationToken>()),
                Times.Once);
            Assert.Contains("Check of 2 contents started in background: run check-1", page.Message, StringComparison.Ordinal);
            var redirect = Assert.IsType<RedirectToPageResult>(result);
            Assert.Equal("check-0", redirect.RouteValues!["CheckId"]);
            Assert.Equal(PinCheckOutcome.Incomplete, redirect.RouteValues["Outcome"]);
            Assert.Equal(2, redirect.RouteValues["PageIndex"]);
        }

        [Fact]
        public async Task StartCheckStartsARunOnThePinsOfTheChosenStates()
        {
            // Setup.
            ChunkPinState[] pinStates = [ChunkPinState.Incomplete, ChunkPinState.Unprocessed];
            pinsCheckServiceMock.Setup(s => s.StartCheckAsync(
                    It.IsAny<IEnumerable<ChunkPinState>?>(),
                    It.IsAny<IEnumerable<SwarmReference>?>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(AddCheck("check-1", pinStates));

            // Action.
            var result = await page.OnPostStartCheckAsync(pinStates, null);

            // Assert.
            pinsCheckServiceMock.Verify(
                s => s.StartCheckAsync(
                    pinStates,
                    It.Is<IEnumerable<SwarmReference>?>(r => r != null && !r.Any()),
                    It.IsAny<CancellationToken>()),
                Times.Once);
            Assert.IsType<RedirectToPageResult>(result);
            Assert.Contains("the pins in state Incomplete, Unprocessed", page.Message, StringComparison.Ordinal);
        }

        [Theory]
        [InlineData("locked", "another check of the pins is running")]
        [InlineData("deprecated chunks", "migrate their chunks first")]
        [InlineData("states and references", "not both")]
        public async Task StartCheckTellsWhyARunWasNotStarted(string refusal, string expectedMessage)
        {
            // Setup.
            pinsCheckServiceMock.Setup(s => s.StartCheckAsync(
                    It.IsAny<IEnumerable<ChunkPinState>?>(),
                    It.IsAny<IEnumerable<SwarmReference>?>(),
                    It.IsAny<CancellationToken>()))
                .ThrowsAsync(refusal switch
                {
                    "locked" => new ResourceLockException("A check is still running"),
                    "deprecated chunks" => new DeprecatedChunksNotMigratedException("migrate their chunks first"),
                    _ => new ArgumentException("A check takes the requested references, or the pins of the requested states: not both")
                });

            // Action.
            var result = await page.OnPostStartCheckAsync([ChunkPinState.Incomplete], Reference(1).ToString());

            // Assert.
            Assert.IsType<RedirectToPageResult>(result);
            Assert.Contains("was not started", page.Message, StringComparison.Ordinal);
            Assert.Contains(expectedMessage, page.Message, StringComparison.Ordinal);
        }

        [Fact]
        public async Task StartCheckRefusesAReferenceThatIsNotOne()
        {
            // Action.
            var result = await page.OnPostStartCheckAsync(null, $"{Reference(1)}\nnot a reference");

            // Assert.
            Assert.IsType<RedirectToPageResult>(result);
            Assert.Contains("was not started", page.Message, StringComparison.Ordinal);
            pinsCheckServiceMock.Verify(
                s => s.StartCheckAsync(
                    It.IsAny<IEnumerable<ChunkPinState>?>(),
                    It.IsAny<IEnumerable<SwarmReference>?>(),
                    It.IsAny<CancellationToken>()),
                Times.Never);
        }

        [Fact]
        public async Task StartImportStartsAnImportOfTheContentsAskedForAndComesBackToTheList()
        {
            // Setup.
            var import = AddImport("import-1", "node-1", references: [Reference(1), Reference(2)]);
            nodePinsImportServiceMock.Setup(s => s.StartImportAsync(
                    It.IsAny<string>(),
                    It.IsAny<bool>(),
                    It.IsAny<IEnumerable<SwarmReference>?>()))
                .ReturnsAsync(import);
            page.ImportId = "import-0";
            page.ImportOutcome = NodePinImportOutcome.Failed;
            page.PageIndex = 2;

            // Action.
            var result = await page.OnPostStartImportAsync("node-1", false, $"{Reference(1)}\r\n  {Reference(2)}, ");

            // Assert.
            //never an import with no reference, which would take every pin of the node, and never an unpin
            nodePinsImportServiceMock.Verify(
                s => s.StartImportAsync(
                    "node-1",
                    false,
                    It.Is<IEnumerable<SwarmReference>?>(r => r != null && r.SequenceEqual(new[] { Reference(1), Reference(2) }))),
                Times.Once);
            Assert.Contains("Import of 2 contents from node node-1 started in background: import import-1, job job-1", page.Message, StringComparison.Ordinal);
            var redirect = Assert.IsType<RedirectToPageResult>(result);
            Assert.Equal("import-0", redirect.RouteValues!["ImportId"]);
            Assert.Equal(NodePinImportOutcome.Failed, redirect.RouteValues["ImportOutcome"]);
            Assert.Equal(2, redirect.RouteValues["PageIndex"]);
        }

        [Fact]
        public async Task StartImportStartsAnImportOfEveryPinOfTheNodeUnpinningThem()
        {
            // Setup.
            nodePinsImportServiceMock.Setup(s => s.StartImportAsync(
                    It.IsAny<string>(),
                    It.IsAny<bool>(),
                    It.IsAny<IEnumerable<SwarmReference>?>()))
                .ReturnsAsync(AddImport("import-1", "node-1", unpin: true));

            // Action.
            var result = await page.OnPostStartImportAsync("node-1", true, null);

            // Assert.
            nodePinsImportServiceMock.Verify(
                s => s.StartImportAsync(
                    "node-1",
                    true,
                    It.Is<IEnumerable<SwarmReference>?>(r => r != null && !r.Any())),
                Times.Once);
            Assert.IsType<RedirectToPageResult>(result);
            Assert.Contains("Import of every pin of the node from node node-1 started in background, unpinning them on the node", page.Message, StringComparison.Ordinal);
        }

        [Theory]
        [InlineData("locked", "an import of the node is still running")]
        [InlineData("deprecated chunks", "migrate their chunks first")]
        public async Task StartImportTellsWhyAnImportWasNotStarted(string refusal, string expectedMessage)
        {
            // Setup.
            nodePinsImportServiceMock.Setup(s => s.StartImportAsync(
                    It.IsAny<string>(),
                    It.IsAny<bool>(),
                    It.IsAny<IEnumerable<SwarmReference>?>()))
                .ThrowsAsync(refusal == "locked" ?
                    new ResourceLockException("An import is still running") :
                    new DeprecatedChunksNotMigratedException("migrate their chunks first"));

            // Action.
            var result = await page.OnPostStartImportAsync("node-1", false, Reference(1).ToString());

            // Assert.
            Assert.IsType<RedirectToPageResult>(result);
            Assert.Contains("The import from node node-1 was not started", page.Message, StringComparison.Ordinal);
            Assert.Contains(expectedMessage, page.Message, StringComparison.Ordinal);
        }

        [Fact]
        public async Task StartImportRefusesAReferenceThatIsNotOne()
        {
            // Action.
            var result = await page.OnPostStartImportAsync("node-1", false, $"{Reference(1)}\nnot a reference");

            // Assert.
            Assert.IsType<RedirectToPageResult>(result);
            Assert.Contains("was not started", page.Message, StringComparison.Ordinal);
            nodePinsImportServiceMock.Verify(
                s => s.StartImportAsync(
                    It.IsAny<string>(),
                    It.IsAny<bool>(),
                    It.IsAny<IEnumerable<SwarmReference>?>()),
                Times.Never);
        }

        [Theory]
        [InlineData("asked", "stop asked")]
        [InlineData("ended", "already ended, Completed")]
        [InlineData("unknown", "Run check-1 of the pins check not found")]
        [InlineData("malformed", "Run check-1 of the pins check not found")] //an id that is not one, as the db refuses it
        public async Task StopCheckAsksTheRunToStopAndTellsTheOutcome(string outcome, string expectedMessage)
        {
            // Setup.
            var check = AddCheck("check-1");
            if (outcome == "ended")
            {
                check.Start(0, []);
                check.Complete();
            }
            var setup = pinsCheckServiceMock.Setup(s => s.StopCheckAsync("check-1", It.IsAny<CancellationToken>()));
            switch (outcome)
            {
                case "unknown": setup.ThrowsAsync(new ScriniumEntityNotFoundException("Can't find key check-1")); break;
                case "malformed": setup.ThrowsAsync(new FormatException("'check-1' is not a valid 24 digit hex string.")); break;
                default: setup.ReturnsAsync(check); break;
            }

            // Action.
            var result = await page.OnPostStopCheckAsync("check-1");

            // Assert.
            Assert.IsType<RedirectToPageResult>(result);
            Assert.Contains(expectedMessage, page.Message, StringComparison.Ordinal);
        }

        // Helpers.
        /// <summary>
        /// Add a run of the pins check to the ones the service answers, by id too
        /// </summary>
        private PinsCheck AddCheck(
            string id,
            IEnumerable<ChunkPinState>? pinStates = null,
            IEnumerable<SwarmReference>? references = null)
        {
            var check = new PinsCheck(pinStates, references);
            ReflectionHelper.SetValue(check, c => c.Id, id);
            checks.Add(check);
            pinsCheckServiceMock.Setup(s => s.GetCheckAsync(id, It.IsAny<CancellationToken>())).ReturnsAsync(check);
            return check;
        }

        /// <summary>
        /// Add an import of the pins of a node to the ones the service answers, by id too
        /// </summary>
        private NodePinsImport AddImport(
            string id,
            string nodeId,
            bool unpin = false,
            IEnumerable<SwarmReference>? references = null)
        {
            var import = new NodePinsImport(nodeId, unpin, references);
            ReflectionHelper.SetValue(import, i => i.Id, id);
            import.SetJobId("job-1");
            imports.Add(import);
            nodePinsImportServiceMock.Setup(s => s.GetImportAsync(id)).ReturnsAsync(import);
            return import;
        }

        /// <summary>
        /// Add to the db the record of a content in an import, each one a minute after the previous
        /// </summary>
        private NodePinImport AddImportRecord(int seed, SwarmReference reference, string nodeId, Action<NodePinImport> setOutcome)
        {
            var record = new NodePinImport(new NodePinsImport(nodeId, false), nodeId, reference);
            ReflectionHelper.SetValue(record, r => r.Id, $"record-{seed}");
            ReflectionHelper.SetValue(record, r => r.CreationDateTime, new DateTime(2026, 11, 24, 10, seed, 0, DateTimeKind.Utc));
            setOutcome(record);
            importRecords.Add(record);
            return record;
        }

        /// <summary>
        /// Add a pin to the db in the given state, each one a minute after the previous: with no reference it is
        /// the pin an upload creates before it knows its content
        /// </summary>
        private ChunkPin AddPin(int seed, SwarmReference? reference, ChunkPinState state)
        {
            var pin = new ChunkPin(reference);
            ReflectionHelper.SetValue(pin, p => p.Id, $"pin-{seed}");
            ReflectionHelper.SetValue(pin, p => p.CreationDateTime, new DateTime(2026, 11, 24, 8, 0, 0, DateTimeKind.Utc).AddMinutes(seed));
            if (state == ChunkPinState.Succeeded)
                pin.UpdateProcessed([], 3);
            else if (state == ChunkPinState.Incomplete)
                pin.UpdateProcessed([MissingChunkHash], 2);
            chunkPins.Add(pin);
            return pin;
        }

        /// <summary>
        /// The record of a content in an import
        /// </summary>
        private static NodePinImport NewImportRecord(NodePinsImport import, int seed, Action<NodePinImport> setOutcome)
        {
            var record = new NodePinImport(import, import.NodeId, Reference(seed));
            ReflectionHelper.SetValue(record, r => r.Id, $"record-{seed}");
            setOutcome(record);
            return record;
        }

        /// <summary>
        /// The record of a content in a run of the pins check, found complete
        /// </summary>
        private static PinCheck NewPinCheck(PinsCheck check, int seed)
        {
            var record = new PinCheck(check, Reference(seed));
            ReflectionHelper.SetValue(record, r => r.Id, $"record-{seed}");
            record.SetChecked(3, 0, 0);
            return record;
        }

        private static SwarmReference Reference(int seed) => $"cc{seed:x62}";
    }
}
