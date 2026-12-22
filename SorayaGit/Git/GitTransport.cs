using System.IO.Compression;
using Microsoft.AspNetCore.Http.Features;
using SorayaGit.Controllers;

namespace SorayaGit.Git;

/// <summary>Clone, fetch and push for repositories stored in SQL Server, over HTTP and SSH.</summary>
public static class GitTransport
{
    /// <returns>True when the request was served without errors.</returns>
    public static async Task<bool> ServeHttpAsync(HttpContext context, string path, string action, string user, ILogger logger)
    {
        var response = context.Response;
        if (!GitStorage.Exists(path))
        {
            response.StatusCode = StatusCodes.Status404NotFound;
            return false;
        }

        var advertise = action == "info/refs" && HttpMethods.IsGet(context.Request.Method);
        var service = advertise ? context.Request.Query["service"].ToString() : action;
        if (service is not ("git-upload-pack" or "git-receive-pack") || (!advertise && !HttpMethods.IsPost(context.Request.Method)))
        {
            response.StatusCode = StatusCodes.Status403Forbidden;
            await response.WriteAsync("Only the smart HTTP protocol is supported: please upgrade your git client.");
            return false;
        }

        response.Headers.CacheControl = "no-cache, max-age=0, must-revalidate";
        response.ContentType = $"application/x-{service}-{(advertise ? "advertisement" : "result")}";
        if (context.Features.Get<IHttpBodyControlFeature>() is { } body) body.AllowSynchronousIO = true;

        Stream input = context.Request.Body;
        if (context.Request.Headers.ContentEncoding.ToString().Contains("gzip", StringComparison.OrdinalIgnoreCase))
            input = new GZipStream(input, CompressionMode.Decompress);

        try
        {
            await Task.Run(() =>
            {
                var store = GitStorage.Sql!.Store(GitStorage.NameOf(path)!);
                if (!advertise)
                {
                    Serve(store, service, path, user, input, response.Body, stateless: true, context.RequestServices.GetRequiredService<IServiceScopeFactory>());
                    return;
                }
                PktLine.Write(response.Body, $"# service={service}\n");
                PktLine.Flush(response.Body);
                if (service == "git-upload-pack") new UploadPack(store).Advertise(response.Body);
                else new ReceivePack(store).Advertise(response.Body);
            }, context.RequestAborted);
            return true;
        }
        catch (GitProtocolException ex)
        {
            logger.LogWarning("Git {Service} on {Path} refused: {Message}", service, path, ex.Message);
            if (!response.HasStarted) PktLine.Write(response.Body, $"ERR {ex.Message}\n");
            return false;
        }
        catch (Exception ex) when (context.RequestAborted.IsCancellationRequested)
        {
            logger.LogInformation("Git {Service} on {Path} interrupted by the client: {Message}", service, path, ex.Message);
            return false;
        }
    }

    /// <summary>A whole conversation on one connection.</summary>
    public static void ServeSsh(string service, string path, string user, Stream input, Stream output, IServiceScopeFactory services)
    {
        var store = GitStorage.Sql!.Store(GitStorage.NameOf(path)!);
        if (service == "git-upload-pack") new UploadPack(store).Advertise(output);
        else new ReceivePack(store).Advertise(output);
        Serve(store, service, path, user, input, output, stateless: false, services);
    }

    private static void Serve(SqlGitStore store, string service, string path, string user, Stream input, Stream output, bool stateless, IServiceScopeFactory services)
    {
        if (service == "git-upload-pack") new UploadPack(store).Serve(input, output, stateless);
        else new ReceivePack(store).Serve(input, output, (objects, refs) => Authorize(objects, refs, path, user, services).GetAwaiter().GetResult());
    }

    /// <summary>The same checks that the pre-receive hook does for repositories on disk, but a failure refuses the push.</summary>
    private static async Task<string?> Authorize(Quarantine objects, IReadOnlyList<PushedRef> refs, string path, string user, IServiceScopeFactory services)
    {
        var name = GitStorage.NameOf(path)!;
        await using var scope = services.CreateAsyncScope();
        var hooks = ActivatorUtilities.CreateInstance<HooksController>(scope.ServiceProvider);
        var request = new PreReceiveRequest
        {
            RepoName = name,
            PushUser = user,
            Updates = refs.Select(r => new RefUpdate { RefName = r.Name, OldSha = r.Old.ToString(), NewSha = r.New.ToString(), IsForcePush = r.IsForce }).ToList()
        };
        var response = await GitStorage.WithIncoming(name, objects, () => hooks.PreReceive(request));
        return response is Microsoft.AspNetCore.Mvc.OkObjectResult { Value: PreReceiveResponse answer }
            ? answer.Allowed ? null : answer.Message ?? "push rejected by server policy"
            : "push rejected: the protection rules could not be checked";
    }
}
