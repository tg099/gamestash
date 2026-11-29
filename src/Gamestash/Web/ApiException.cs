namespace Gamestash.Web;

/// <summary>
/// An expected failure with a stable code (e.g. "username_taken"). The web UI translates the code;
/// the API answers <c>{"error": code}</c> with the status.
/// </summary>
public sealed class ApiException(int status, string code) : Exception(code)
{
    public int Status { get; } = status;
    public string Code { get; } = code;

    public static ApiException BadRequest(string code) => new(StatusCodes.Status400BadRequest, code);
    public static ApiException NotFound() => new(StatusCodes.Status404NotFound, "not_found");
    public static ApiException Forbidden(string code = "forbidden") => new(StatusCodes.Status403Forbidden, code);
    public static ApiException Conflict(string code) => new(StatusCodes.Status409Conflict, code);

    public static IResult Result(int status, string code) => Results.Json(new { error = code }, statusCode: status);
}
