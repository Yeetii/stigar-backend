using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Stigar.Api.Endpoints.Admin;

namespace Stigar.Workers.Tests;

public class WipeHangfireQueueTests
{
    [Theory]
    [InlineData(null, StatusCodes.Status401Unauthorized)]
    [InlineData("test-key", StatusCodes.Status409Conflict)]
    public void Handle_RejectsUnsafeQueueWipe(string? key, int expectedStatus)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["AdminApiKey"] = "test-key" }).Build();
        var context = new DefaultHttpContext();
        if (key is not null)
            context.Request.Headers["x-admin-key"] = key;

        var endpoint = new WipeHangfireQueue(configuration);

        Assert.Equal(expectedStatus, Assert.IsAssignableFrom<IStatusCodeHttpResult>(
            endpoint.Handle(context)).StatusCode);
    }
}
