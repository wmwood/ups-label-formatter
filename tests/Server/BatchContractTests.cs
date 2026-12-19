using System.Text.Json;
using Server.Contracts;

namespace Server.Tests;

public class BatchContractTests
{
    [Fact]
    public void SerializesOrderedStatusWithTheWireNames()
    {
        var snapshot = new BatchSnapshot(
            "synthetic-example",
            BatchState.Partial,
            [new FileOutcome(1, BatchState.Completed, 1, [new PageOutcome(1, [])])],
            [new LabelResult("label-one", 1, 1, 1, "file-01-page-01-label-01.jpg", false)],
            true);

        var json = JsonSerializer.SerializeToElement(snapshot, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        Assert.Equal("Partial", json.GetProperty("state").GetString());
        Assert.True(json.GetProperty("archiveAvailable").GetBoolean());
        Assert.Equal(1, json.GetProperty("files")[0].GetProperty("pages")[0].GetProperty("pageNumber").GetInt32());
        Assert.Equal("file-01-page-01-label-01.jpg", json.GetProperty("labels")[0].GetProperty("fileName").GetString());
        Assert.False(json.GetProperty("labels")[0].GetProperty("lowResolution").GetBoolean());
        Assert.False(json.TryGetProperty("accessToken", out _));
    }
}
