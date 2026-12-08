"""
Count Watt's Left downloads (and Neptune's) and print Watt's Left's as JSON. Run daily by
.github/workflows/download-stats.yml, which publishes the output as
downloads.json on the `stats` branch:

  https://raw.githubusercontent.com/frishberg/Watts-Left/stats/downloads.json

  github  .exe downloads across every GitHub release
  store   successful Microsoft Store installs since launch (null without a Store sign-in)
  total   github + store

Neptune (github.com/frishberg/Neptune, the author's other app) is counted here too, with the same sign-in,
because that sign-in belongs to this repo's secrets. Its numbers, same shape, go to the file named by
NEPTUNE_OUT and are published beside downloads.json as neptune.json. Neptune can never hold up Watt's Left: if
its count can't be produced (GitHub or the Store errors out), a warning is printed, neptune.json is not
written, and Neptune's site simply shows no number that day. A too-low count is never published.

Store auth: individual developer accounts can't create the Entra application the
Store analytics docs describe, so this signs in as a Partner Center user through
Microsoft's public Azure CLI client and keeps that sign-in alive with its refresh
token. Each run gets a new refresh token, which the workflow saves back into the
repo secret. Use a user with read-only analytics access and no admin roles
(stats@frishberg.onmicrosoft.com), so a leaked token can only read analytics.

Env vars:
  GITHUB_TOKEN          optional, lifts the GitHub API rate limit
  STORE_REFRESH_TOKEN   refresh token from the last run; without it store is null
  STORE_SIGN_IN         "true" to sign in from scratch with a device code (shown in the log). Blocked since
                        October 2026 by the tenant's security defaults; sign in with .github/store_sign_in.py instead
  NEW_REFRESH_TOKEN     file to write the new refresh token to
  NEPTUNE_OUT           file to write Neptune's count to; without it Neptune isn't counted
"""
import json
import os
import sys
import time
import urllib.error
import urllib.parse
import urllib.request
from datetime import datetime, timezone

WATTS_LEFT = {"repo": "frishberg/Watts-Left", "store_id": "9N39TLT3SXV6"}
NEPTUNE = {"repo": "frishberg/Neptune", "store_id": "9MV92CXXPPPV"}
SINCE = "09/01/2026"  # before the first Store release of either app; the Store API takes M/D/YYYY
TENANT = "cf4276a7-667e-4efe-908e-0ea326086144"  # frishberg.onmicrosoft.com
CLIENT = "04b07795-8ddb-461a-bbee-02f9e1bf7b46"  # Microsoft's public Azure CLI client
RESOURCE = "https://manage.devcenter.microsoft.com"
LOGIN = f"https://login.microsoftonline.com/{TENANT}/oauth2"


def get_json(url, headers=None, data=None):
    """GET (or POST) and parse JSON. A 429 or 503 is retried after the wait the server asks for (Retry-After), or
    15, 30, 60 seconds when it doesn't say; anything else, or the fourth refusal, is raised."""
    for attempt in range(4):
        req = urllib.request.Request(url, data=data, headers=headers or {})
        try:
            with urllib.request.urlopen(req, timeout=60) as r:
                return json.load(r)
        except urllib.error.HTTPError as e:
            if e.code not in (429, 503) or attempt == 3:
                raise
            try:
                wait = min(int(e.headers.get("Retry-After")), 120)
            except (AttributeError, TypeError, ValueError):   # no header, or a date instead of seconds
                wait = 15 * 2 ** attempt
            print(f"HTTP {e.code} from {url.split('?')[0]}; waiting {wait}s (try {attempt + 1} of 4)", file=sys.stderr, flush=True)
            time.sleep(wait)


def post_form(url, form):
    """POST a form to the sign-in endpoint; error replies come back as JSON too."""
    try:
        return get_json(url, data=urllib.parse.urlencode(form).encode())
    except urllib.error.HTTPError as e:
        return json.loads(e.read() or b"{}")


def github_downloads(repo):
    headers = {"Accept": "application/vnd.github+json"}
    if os.environ.get("GITHUB_TOKEN"):
        headers["Authorization"] = "Bearer " + os.environ["GITHUB_TOKEN"]
    total, page = 0, 1
    while True:
        releases = get_json(f"https://api.github.com/repos/{repo}/releases?per_page=100&page={page}", headers)
        total += sum(a["download_count"] for r in releases for a in r["assets"] if a["name"].endswith(".exe"))
        if len(releases) < 100:
            return total
        page += 1


def device_code_sign_in():
    code = post_form(LOGIN + "/devicecode", {"client_id": CLIENT, "resource": RESOURCE})
    if "device_code" not in code:
        sys.exit(f"Sign-in failed: {code.get('error_description', code)}")
    print(code["message"] + " Sign in as stats@frishberg.onmicrosoft.com.", file=sys.stderr, flush=True)
    deadline = time.time() + int(code["expires_in"])
    token = {}
    while time.time() < deadline:
        time.sleep(int(code.get("interval", 5)))
        token = post_form(LOGIN + "/token", {
            "grant_type": "device_code", "client_id": CLIENT, "resource": RESOURCE, "code": code["device_code"]})
        if "access_token" in token:
            return token
        if token.get("error") not in ("authorization_pending", "slow_down"):
            break
    sys.exit(f"Sign-in failed: {token.get('error_description', 'timed out')}")


def store_token():
    """Sign in once per run (this renews the refresh token once), and share the access token between the apps."""
    if os.environ.get("STORE_SIGN_IN") == "true":
        token = device_code_sign_in()
    elif os.environ.get("STORE_REFRESH_TOKEN"):
        token = post_form(LOGIN + "/token", {
            "grant_type": "refresh_token", "client_id": CLIENT, "resource": RESOURCE,
            "refresh_token": os.environ["STORE_REFRESH_TOKEN"].strip()})
        if "access_token" not in token:
            sys.exit("Store sign-in was rejected (expired, revoked, or STORE_REFRESH_TOKEN was pasted incompletely); "
                     "on your PC run 'python .github/store_sign_in.py' and paste the new token into STORE_REFRESH_TOKEN.\n"
                     + token.get("error_description", ""))
    else:
        return None
    if os.environ.get("NEW_REFRESH_TOKEN") and token.get("refresh_token"):
        with open(os.environ["NEW_REFRESH_TOKEN"], "w") as f:
            f.write(token["refresh_token"])
    return token["access_token"]


def store_installs(store_id, token):
    """Store installs since launch, total and by market (ISO 3166 country code), or (None, None) without a sign-in."""
    if not token:
        return None, None
    url = "https://manage.devcenter.microsoft.com/v1.0/my/analytics/installs?" + urllib.parse.urlencode({
        "applicationId": store_id,
        "startDate": SINCE,
        "endDate": datetime.now(timezone.utc).strftime("%m/%d/%Y"),
        "aggregationLevel": "month",
        "groupby": "market",
    })
    markets = {}
    while url:
        page = get_json(url, {"Authorization": "Bearer " + token})
        for row in page.get("Value", []):
            market = row.get("market") or "Unknown"
            markets[market] = markets.get(market, 0) + row.get("successfulInstallCount", 0)
        url = page.get("@nextLink") and urllib.parse.urljoin(url, page["@nextLink"])
    total = sum(markets.values())
    return total, dict(sorted(markets.items(), key=lambda kv: (-kv[1], kv[0])))


def rounded(n):
    """For the badge: rounded down, so it never claims more than was counted. 577 -> "500+", 1,140 -> "1.1k+",
    23,900 -> "23k+". Under 100 it's the exact number."""
    if n < 100:
        return str(n)
    if n < 1000:
        return f"{n // 100 * 100}+"
    if n < 10_000:
        k = n // 100 / 10
        return f"{k:g}k+"
    return f"{n // 1000}k+"


def count(app, token):
    """One app's numbers, in the shape the sites and the README badge read."""
    github = github_downloads(app["repo"])
    store, markets = store_installs(app["store_id"], token)
    total = github + (store or 0)
    return {
        "total": total,
        "total_label": rounded(total),
        "github": github,
        "store": store,
        # Store installs only; GitHub doesn't record where .exe downloads come from.
        "countries": None if markets is None else sum(1 for m in markets if m != "Unknown"),
        "store_by_country": markets,
        "updated": datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
    }


def main() -> int:
    token = store_token()
    # Watt's Left first and unprotected, exactly as before: if it can't be counted the run fails and says why.
    json.dump(count(WATTS_LEFT, token), sys.stdout, indent=2)
    print()
    out = os.environ.get("NEPTUNE_OUT")
    if out:
        time.sleep(5)  # a breath between the two apps' Store calls
        try:
            neptune = count(NEPTUNE, token)
        except Exception as e:  # anything at all: Neptune's trouble must not cost Watt's Left its numbers
            what = f"HTTP {e.code} from {e.url.split('?')[0]}" if isinstance(e, urllib.error.HTTPError) else f"{type(e).__name__}: {e}"
            print(f"::warning title=Neptune's count was not published::{what}", file=sys.stderr, flush=True)
            if os.path.exists(out):
                os.remove(out)
        else:
            with open(out, "w") as f:
                json.dump(neptune, f, indent=2)
                f.write("\n")
    return 0


if __name__ == "__main__":
    sys.exit(main())
