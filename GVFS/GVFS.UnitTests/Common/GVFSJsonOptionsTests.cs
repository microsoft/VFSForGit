using GVFS.Common;
using GVFS.Common.NamedPipes;
using GVFS.Common.Tracing;
using GVFS.Tests.Should;
using GVFS.UnitTests.Category;
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.Net;
using System.Text.Json;

namespace GVFS.UnitTests.Common
{
    [TestFixture]
    public class GVFSJsonOptionsTests
    {
        [TestCase]
        public void SerializeMetadataWithoutReflection()
        {
            EventMetadata metadata = new EventMetadata
            {
                { "Count", 42 },
                { "Status", HttpStatusCode.OK },
                { "Level", EventLevel.Warning },
                { "Nested", new EventMetadata { { "Enabled", true } } },
                { "Strings", new Dictionary<string, string> { { "Value", "text" }, { "Missing", null } } },
                { "Missing", null },
            };

            using (JsonDocument document = JsonDocument.Parse(GVFSJsonOptions.Serialize(metadata)))
            {
                document.RootElement.GetProperty("Count").GetInt32().ShouldEqual(42);
                document.RootElement.GetProperty("Status").GetInt32().ShouldEqual(200);
                document.RootElement.GetProperty("Level").GetString().ShouldEqual("Warning");
                document.RootElement.GetProperty("Nested").GetProperty("Enabled").GetBoolean().ShouldEqual(true);
                document.RootElement.GetProperty("Strings").GetProperty("Value").GetString().ShouldEqual("text");
                document.RootElement.GetProperty("Strings").GetProperty("Missing").ValueKind.ShouldEqual(JsonValueKind.Null);
                document.RootElement.GetProperty("Missing").ValueKind.ShouldEqual(JsonValueKind.Null);
            }
        }

        [TestCase]
        public void DeserializeMetadataWithoutReflection()
        {
            EventMetadata metadata = GVFSJsonOptions.Deserialize<EventMetadata>("{\"Count\":42,\"Enabled\":true,\"Text\":\"value\",\"Missing\":null}");

            metadata["Count"].ShouldEqual(42);
            metadata["Enabled"].ShouldEqual(true);
            metadata["Text"].ShouldEqual("value");
            metadata["Missing"].ShouldEqual(null);
        }

        [TestCase]
        public void RoundTripDerivedNamedPipeResponse()
        {
            NamedPipeMessages.BaseResponse<NamedPipeMessages.GetActiveRepoListRequest> response =
                new NamedPipeMessages.GetActiveRepoListRequest.Response
                {
                    State = NamedPipeMessages.CompletionState.Success,
                    RepoList = new List<string> { "mock:\\repo" },
                };

            NamedPipeMessages.GetActiveRepoListRequest.Response result =
                NamedPipeMessages.GetActiveRepoListRequest.Response.FromMessage(response.ToMessage());

            result.State.ShouldEqual(NamedPipeMessages.CompletionState.Success);
            result.RepoList.ShouldMatchInOrder(new[] { "mock:\\repo" });
        }

        [TestCase]
        [Category(CategoryConstants.ExceptionExpected)]
        public void RejectTypesWithoutSourceGeneratedMetadata()
        {
            UnregisteredType value = new UnregisteredType { Name = "value" };

            Assert.Throws<NotSupportedException>(() => GVFSJsonOptions.Serialize(value));
            Assert.Throws<NotSupportedException>(() => GVFSJsonOptions.Serialize(value, typeof(UnregisteredType)));
            Assert.Throws<NotSupportedException>(() => GVFSJsonOptions.Deserialize<UnregisteredType>("{\"Name\":\"value\"}"));
        }

        public class UnregisteredType
        {
            public string Name { get; set; }
        }
    }
}
