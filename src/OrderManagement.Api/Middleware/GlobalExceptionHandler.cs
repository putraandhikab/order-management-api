using System.Text.Json;
using FluentValidation;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OrderManagement.Api.Domain.Exceptions;

namespace OrderManagement.Api.Middleware;

public sealed class GlobalExceptionHandler(ILogger<GlobalExceptionHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(
        HttpContext httpContext,
        Exception exception,
        CancellationToken cancellationToken)
    {
        var correlationId = httpContext.Items.TryGetValue(CorrelationIdMiddleware.ItemKey, out var value)
            ? value?.ToString() ?? httpContext.TraceIdentifier
            : httpContext.TraceIdentifier;

        var problemDetails = BuildProblemDetails(httpContext, exception, correlationId);
        var statusCode = problemDetails.Status ?? StatusCodes.Status500InternalServerError;

        if (statusCode >= StatusCodes.Status500InternalServerError)
        {
            logger.LogError(
                exception,
                "Unhandled exception while processing {Method} {Path}. CorrelationId={CorrelationId}",
                httpContext.Request.Method,
                httpContext.Request.Path,
                correlationId);
        }
        else
        {
            logger.LogWarning(
                "Request failed with status {StatusCode} ({ErrorCode}) on {Method} {Path}: {Message}. CorrelationId={CorrelationId}",
                statusCode,
                problemDetails.Extensions.TryGetValue("errorCode", out var code) ? code : "UNKNOWN",
                httpContext.Request.Method,
                httpContext.Request.Path,
                problemDetails.Detail,
                correlationId);
        }

        httpContext.Response.StatusCode = statusCode;
        httpContext.Response.ContentType = "application/problem+json";

        await httpContext.Response.WriteAsJsonAsync(problemDetails, cancellationToken);
        return true;
    }

    private static ProblemDetails BuildProblemDetails(
        HttpContext httpContext,
        Exception exception,
        string correlationId)
    {
        ProblemDetails problem;

        switch (exception)
        {
            case AppException appEx:
                problem = CreateBaseProblem(
                    httpContext,
                    appEx.StatusCode,
                    appEx.Title,
                    appEx.Message,
                    appEx.ErrorCode,
                    correlationId);

                if (appEx.Extensions is not null)
                {
                    foreach (var kvp in appEx.Extensions)
                    {
                        problem.Extensions[kvp.Key] = kvp.Value;
                    }
                }
                break;

            case ValidationException validationEx:
                problem = CreateBaseProblem(
                    httpContext,
                    StatusCodes.Status400BadRequest,
                    "Validation Failed",
                    "One or more validation errors occurred.",
                    "VALIDATION_ERROR",
                    correlationId);

                problem.Extensions["errors"] = validationEx.Errors
                    .GroupBy(e => e.PropertyName)
                    .ToDictionary(
                        g => string.IsNullOrWhiteSpace(g.Key) ? "request" : g.Key,
                        g => g.Select(e => e.ErrorMessage).Distinct().ToArray());
                break;

            case BadHttpRequestException or JsonException:
                problem = CreateBaseProblem(
                    httpContext,
                    StatusCodes.Status400BadRequest,
                    "Invalid Request Payload",
                    "The request body is malformed or contains invalid data types.",
                    "INVALID_REQUEST_BODY",
                    correlationId);
                break;

            case DbUpdateConcurrencyException:
                problem = CreateBaseProblem(
                    httpContext,
                    StatusCodes.Status409Conflict,
                    "Concurrency Conflict",
                    "The resource was modified concurrently by another request. Please refresh and try again.",
                    "CONCURRENCY_CONFLICT",
                    correlationId);
                break;

            default:
                problem = CreateBaseProblem(
                    httpContext,
                    StatusCodes.Status500InternalServerError,
                    "Internal Server Error",
                    "An unexpected error occurred while processing the request.",
                    "INTERNAL_SERVER_ERROR",
                    correlationId);
                break;
        }

        return problem;
    }

    public static ProblemDetails CreateBaseProblem(
        HttpContext httpContext,
        int statusCode,
        string title,
        string detail,
        string errorCode,
        string correlationId)
    {
        var problem = new ProblemDetails
        {
            Type = $"https://httpstatuses.com/{statusCode}",
            Title = title,
            Status = statusCode,
            Detail = detail,
            Instance = httpContext.Request.Path
        };

        problem.Extensions["errorCode"] = errorCode;
        problem.Extensions["correlationId"] = correlationId;
        problem.Extensions["timestamp"] = DateTimeOffset.UtcNow;

        return problem;
    }
}
