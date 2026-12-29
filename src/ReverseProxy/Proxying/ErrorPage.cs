using System.Net;
using System.Text;
using Microsoft.AspNetCore.Http;

namespace ReverseProxy.Proxying;

internal static class ErrorPage
{
    public static async Task WriteAsync(HttpContext context, string title, string text)
    {
        var response = context.Response;
        var html = context.Request.Headers.Accept.ToString().Contains("text/html", StringComparison.OrdinalIgnoreCase);
        var body = Encoding.UTF8.GetBytes(html
            ? $"""
               <!doctype html>
               <html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width">
               <title>{WebUtility.HtmlEncode(title)}</title>
               <style>body{"{"}font:16px/1.5 "Segoe UI",system-ui,sans-serif;max-width:34rem;margin:15vh auto;padding:0 1.5rem;color:#1c2733;background:#fff{"}"}h1{"{"}font-size:1.4rem{"}"}p{"{"}color:#4a5866{"}"}
               @media(prefers-color-scheme:dark){"{"}body{"{"}color:#e6ebf0;background:#14191f{"}"}p{"{"}color:#a9b4c0{"}"}{"}"}</style></head>
               <body><h1>{WebUtility.HtmlEncode(title)}</h1><p>{WebUtility.HtmlEncode(text)}</p><p>Status {response.StatusCode}</p></body></html>
               """
            : $"{title}. {text}\n");
        response.Headers.CacheControl = "no-store";
        response.ContentType = html ? "text/html; charset=utf-8" : "text/plain; charset=utf-8";
        response.ContentLength = body.Length;
        if (!HttpMethods.IsHead(context.Request.Method))
        {
            await response.Body.WriteAsync(body, context.RequestAborted);
        }
    }
}
