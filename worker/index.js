/**
 * mailigence.online edge worker.
 *
 * Two jobs:
 *   1. Serve the static landing page from ./site (the `ASSETS` binding).
 *   2. Proxy `/download/<asset>` to the newest GitHub Release asset of the
 *      same name, streamed through Cloudflare.
 *
 * Why proxy at all: GitHub is unreachable for a large share of visitors in
 * mainland China, and the whole point of the download page is that they never
 * have to know GitHub exists. A 300 MB installer also exceeds the 25 MiB
 * per-file limit of Workers static assets, so it cannot live in ./site.
 * Streaming it through the edge gives every visitor a plain
 * https://mailigence.online/download/... link at Cloudflare's speed, while the
 * bytes themselves stay in the free GitHub release storage.
 */
const OWNER = "baiyizhuoait";
const REPO = "Mailigence";

// `releases/latest/download/<name>` always resolves to the newest published
// release, so shipping a new build never needs a worker redeploy.
const LATEST_ASSET = `https://github.com/${OWNER}/${REPO}/releases/latest/download/`;

// Asset names are restricted to this alphabet before they are pasted into the
// upstream URL: without the check, a crafted path (e.g. "../..") would turn the
// proxy into an open relay.
const SAFE_ASSET = /^[A-Za-z0-9][A-Za-z0-9._-]{0,120}$/;

function notFound(message) {
  return new Response(message + "\n", {
    status: 404,
    headers: { "content-type": "text/plain; charset=utf-8" },
  });
}

async function proxyDownload(request, url) {
  const name = decodeURIComponent(url.pathname.slice("/download/".length));
  if (!SAFE_ASSET.test(name)) return notFound("Unknown file.");

  const upstreamHeaders = new Headers({
    // GitHub answers 403 to some requests without a UA; being explicit is
    // cheaper than debugging an intermittent failure.
    "user-agent": "Mailigence-Download-Proxy",
    accept: "application/octet-stream",
  });
  // Forward Range so the browser can resume a half-finished 300 MB download
  // instead of starting over.
  const range = request.headers.get("range");
  if (range) upstreamHeaders.set("range", range);

  const upstream = await fetch(LATEST_ASSET + encodeURIComponent(name), {
    method: request.method === "HEAD" ? "HEAD" : "GET",
    headers: upstreamHeaders,
    redirect: "follow",
  });

  if (!upstream.ok && upstream.status !== 206) return notFound("File not published yet.");

  const headers = new Headers();
  for (const key of [
    "content-type",
    "content-length",
    "content-range",
    "accept-ranges",
    "etag",
    "last-modified",
  ]) {
    const value = upstream.headers.get(key);
    if (value) headers.set(key, value);
  }
  headers.set("content-disposition", `attachment; filename="${name}"`);
  headers.set("cache-control", "public, max-age=3600");

  // `upstream.body` is streamed, never buffered: a 300 MB body must not be held
  // in memory (and would blow the worker's limits if it were).
  return new Response(request.method === "HEAD" ? null : upstream.body, {
    status: upstream.status === 206 ? 206 : 200,
    headers,
  });
}

export default {
  async fetch(request, env) {
    const url = new URL(request.url);
    if (url.pathname.startsWith("/download/")) {
      return proxyDownload(request, url);
    }
    if (url.pathname === "/download" || url.pathname === "/download/") {
      return Response.redirect(`${url.origin}/#download`, 302);
    }
    return env.ASSETS.fetch(request);
  },
};
