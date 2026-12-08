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

using Etherna.Beehive.Domain.Models;
using Etherna.Beehive.Services.Domain;
using Etherna.Beehive.Services.Options;
using Etherna.Beehive.Services.Utilities;
using Etherna.Scrinium.Core.Exceptions;
using Etherna.Scrinium.Core;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Options;
using Moq;
using System;
using System.Threading.Tasks;
using Xunit;

namespace Etherna.Beehive.Pages.Admin
{
    public class NodesModelTest
    {
        // Fields.
        private readonly Mock<IBeeNodeService> beeNodeServiceMock = new();
        private readonly NodesModel page;

        // Constructor.
        public NodesModelTest()
        {
            page = new NodesModel(
                new Mock<IBeeNodeLiveManager>().Object,
                beeNodeServiceMock.Object,
                new OptionsWrapper<BeeNodesOptions>(new BeeNodesOptions()))
            {
                PageContext = new PageContext { HttpContext = new DefaultHttpContext() }
            };
        }

        // Tests.
        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("not a url")]
        [InlineData("bee-node-1/api")] //relative
        public async Task AddRefusesAnUrlThatIsNotOne(string? connectionString)
        {
            // Action.
            var result = await page.OnPostAddAsync(connectionString, true);

            // Assert.
            Assert.IsType<RedirectToPageResult>(result);
            Assert.Contains("The node was not registered", page.Message, StringComparison.Ordinal);
            beeNodeServiceMock.Verify(s => s.AddNodeAsync(It.IsAny<Uri>(), It.IsAny<bool>()), Times.Never);
        }

        [Theory]
        [InlineData(true, "buying postage batches on it")]
        [InlineData(false, "not buying postage batches on it")]
        public async Task AddRegistersTheNodeAtItsUrl(bool enableBatchCreation, string expectedBatchCreation)
        {
            // Setup.
            beeNodeServiceMock.Setup(s => s.AddNodeAsync(It.IsAny<Uri>(), It.IsAny<bool>()))
                .ReturnsAsync((Uri url, bool isBatchCreationEnabled) => NewNode("node-1", url, isBatchCreationEnabled));

            // Action.
            var result = await page.OnPostAddAsync(" http://bee-node-1:1633/ ", enableBatchCreation);

            // Assert.
            Assert.IsType<RedirectToPageResult>(result);
            beeNodeServiceMock.Verify(s => s.AddNodeAsync(new Uri("http://bee-node-1:1633/"), enableBatchCreation), Times.Once);
            Assert.Contains($"Node node-1 registered at http://bee-node-1:1633/, {expectedBatchCreation}", page.Message, StringComparison.Ordinal);
        }

        [Theory]
        [InlineData("removed", "Node node-1 removed: the postage batches it owns stay bound to it")]
        [InlineData("unknown", "Node node-1 not found")]
        [InlineData("malformed", "Node node-1 not found")] //an id that is not one, as the db refuses it
        public async Task RemoveRemovesTheNodeOrTellsItIsNotThere(string outcome, string expectedMessage)
        {
            // Setup.
            var remove = beeNodeServiceMock.Setup(s => s.RemoveNodeAsync("node-1"));
            switch (outcome)
            {
                case "removed": remove.Returns(Task.CompletedTask); break;
                case "unknown": remove.ThrowsAsync(new ScriniumEntityNotFoundException("Can't find key node-1")); break;
                case "malformed": remove.ThrowsAsync(new FormatException("'node-1' is not a valid 24 digit hex string.")); break;
            }

            // Action.
            var result = await page.OnPostRemoveAsync("node-1");

            // Assert.
            Assert.IsType<RedirectToPageResult>(result);
            Assert.Contains(expectedMessage, page.Message, StringComparison.Ordinal);
        }

        [Theory]
        [InlineData("updated", "Node node-1 updated: api url http://bee-node-2:1633/, not buying postage batches on it")]
        [InlineData("unknown", "Node node-1 not found")]
        [InlineData("malformed", "Node node-1 not found")] //an id that is not one, as the db refuses it
        public async Task UpdateChangesTheUrlAndTheBatchPurchasesOfTheNodeOrTellsItIsNotThere(string outcome, string expectedMessage)
        {
            // Setup.
            var update = beeNodeServiceMock.Setup(s => s.UpdateNodeAsync("node-1", new Uri("http://bee-node-2:1633/"), false));
            switch (outcome)
            {
                case "updated": update.Returns(Task.CompletedTask); break;
                case "unknown": update.ThrowsAsync(new ScriniumEntityNotFoundException("Can't find key node-1")); break;
                case "malformed": update.ThrowsAsync(new FormatException("'node-1' is not a valid 24 digit hex string.")); break;
            }

            // Action.
            var result = await page.OnPostUpdateAsync("node-1", "http://bee-node-2:1633/", false);

            // Assert.
            Assert.IsType<RedirectToPageResult>(result);
            beeNodeServiceMock.Verify(s => s.UpdateNodeAsync("node-1", new Uri("http://bee-node-2:1633/"), false), Times.Once);
            Assert.Contains(expectedMessage, page.Message, StringComparison.Ordinal);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("not a url")]
        public async Task UpdateRefusesAnUrlThatIsNotOne(string? connectionString)
        {
            // Action.
            var result = await page.OnPostUpdateAsync("node-1", connectionString, true);

            // Assert.
            Assert.IsType<RedirectToPageResult>(result);
            Assert.Contains("Node node-1 was not updated", page.Message, StringComparison.Ordinal);
            beeNodeServiceMock.Verify(s => s.UpdateNodeAsync(It.IsAny<string>(), It.IsAny<Uri>(), It.IsAny<bool>()), Times.Never);
        }

        // Helpers.
        private static BeeNode NewNode(string id, Uri connectionString, bool isBatchCreationEnabled)
        {
            var node = new BeeNode(connectionString, isBatchCreationEnabled);
            ReflectionHelper.SetValue(node, n => n.Id, id);
            return node;
        }
    }
}
