namespace WRSM.Server.Api;

internal static class WindrosePlusReadFailure
{
    public static bool IsDependencyFailure(Exception exception)
    {
        return exception is HttpRequestException or TaskCanceledException or TimeoutException ||
            IsWindrosePlusConfigurationFailure(exception);
    }

    private static bool IsWindrosePlusConfigurationFailure(Exception exception)
    {
        if (exception is not InvalidOperationException ||
            string.IsNullOrWhiteSpace(exception.Message) ||
            !exception.Message.Contains("WindrosePlus", StringComparison.Ordinal))
        {
            return false;
        }

        return exception.Message.Contains("RCON password", StringComparison.OrdinalIgnoreCase) ||
            exception.Message.Contains("session cookie", StringComparison.OrdinalIgnoreCase) ||
            exception.Message.Contains("wp_session cookie", StringComparison.OrdinalIgnoreCase);
    }

    public static IResult BadGateway()
    {
        return Results.Json(
            new { error = "WindrosePlus unavailable" },
            statusCode: StatusCodes.Status502BadGateway);
    }
}
