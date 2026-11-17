# Room Images on HTML Panels — How They Work and Why They Break

**Read this before changing anything about room image URLs**, in the C# or in the HTML project.
It covers one bug that took weeks to find (1527 Pontius, Nov 2026), how image loading
actually works in Crestron One, and a checklist for new jobs.

---

## The symptom

Room images (room list, Favorites, top bar) are blank in the **Crestron One app on an
iPhone/iPad when it's on the home Wi-Fi**, but:

- they show on the same phone when Wi-Fi is off (5G / remote), and
- they show on the XPanel on the local network.

## The cause (one sentence)

Crestron One **rewrites** image URLs that point at the processor it's connected to into its
own `ch5-img-auth://` scheme before the page sees them, and our page script didn't recognize
that scheme, so it stripped the URL down to a bare filename that pointed nowhere.

## How room images actually load

### 1. The processor builds the URL

`HtmlRoomImagePath()` in `ControlSystem.Navigation.cs` (used by both the room list and
Favorites):

| Panel connection | URL sent |
|---|---|
| Local (`IsConnectedRemotely == false`) | `http://<LAN IP>:<httpPort>/<file>` |
| Remote (`IsConnectedRemotely == true`) | `https://<DDNS>:<httpsPort>/<file>` |

The ports are **read from the processor at startup** (`ControlSystem.cs`, `GET_WEB_PORT` and
`GET_SECURE_WEB_PORT`). Processors vary: http may be 80 or 8080, https 443 or 444. Never
hard-code a port. The startup console line `IP address: … HTTP port: … HTTPS port: …` shows
what was read.

### 2. Crestron One rewrites it (local only)

When the URL's host is the processor the app is connected to (the LAN IP when local), the app
replaces the scheme before delivering the serial join to the page:

```
sent:      http://192.168.0.186:8080/ENTRY.jpg
received:  ch5-img-auth://192.168.0.186:8080/ENTRY.jpg     (https -> ch5-img-auths://)
```

The app then fetches that URL **natively**, so certificates and http restrictions don't
apply. This is the app's own mechanism. CrComLib does not do it (CrComLib only uses this
scheme for video snapshots). **A serial join does not necessarily arrive byte-for-byte as sent.**

### 3. The page loads it

`buildImageCandidates()` must pass `ch5-img-auth://` and `ch5-img-auths://` URLs through
**unchanged**. That check exists in four files:

- `app/project/components/lists/roomListWithFloors.js`
- `app/project/components/lists/roomListNoFloors.js`
- `app/project/components/main/topBar.js`
- `app/project/components/main/topBarHome.js`

If you add a new component that shows processor images, it needs the same line:

```js
if (/^ch5-img-auths?:\/\//i.test(rawUrl)) return [rawUrl];
```

### 4. Remote is different

Remotely the URL host is the DDNS name, which the app does **not** rewrite. The https attempt
then fails, because the processor's certificate is Crestron self-signed and the app refuses it.
The image loads only through the page's fallback `http://<DDNS>:8080/<file>`. Remote images
therefore depend on the **router forwarding external 8080 to the processor's http port**.

> Security note: that forward exposes the processor's web server over plain http to the
> internet, including the config editor API (`/cws/api/configeditor`), which needs no login.
> A publicly trusted certificate for the DDNS name would let https work and remove the need
> for the forward.

## Facts about Crestron One that cost the most time

| Fact | Consequence |
|---|---|
| The page runs from a **downloaded copy** on the phone (`file:///var/mobile/...`), not from the processor | A relative URL like `/BAR.jpg` points at the phone. Don't use relative image URLs. |
| Plain `http://` images are **allowed** (the page is not https, so there's no mixed-content block) | "iOS blocks http" is NOT the cause. |
| `https://` images to the processor's self-signed cert are **refused**, local or remote | Switching local URLs to https makes things worse, not better. |
| Processor-host URLs arrive as `ch5-img-auth://` | Image code must accept that scheme. |

## Do NOT

- **Do not** change local image URLs to https or to the DDNS name. Both were tried, and both
  fail in Crestron One.
- **Do not** hard-code 80/8080/443/444 anywhere in the URL the processor sends.
- **Do not** "normalize" image URLs in JS by keeping only `http(s)://` and reducing everything
  else to a filename. That was the bug.
- **Do not** try installing the processor certificate on the phone, or bundling images into the
  HTML project. The project is generic, and the images live on the processor.

## New job checklist

1. On the processor console, note the http and https ports (startup line, or `webport`).
2. Copy the room images to the processor's web root and confirm from a PC on the LAN:
   `http://<LAN IP>:<httpPort>/<file>` returns the image.
3. Router: forward the external https port, plus external 8080 to the processor's http port, if
   remote images are wanted (read the security note above first).
4. Test the Crestron One app **on Wi-Fi** and **off Wi-Fi**, plus the XPanel.

## Troubleshooting runbook

1. **Get the facts from the phone, not from theory.** Turn on the built-in image log at the
   processor console: **`imglog on`**. It's off by default and goes back off on a program
   restart; `imglog off` turns it off sooner, and `imglog` alone shows the state. Then open the
   room list on the panel.
   - JS: `reportImage()` in `roomListWithFloors.js` always sends `got <idx> <url>`,
     `ok|error|timeout <url>`, and the page `origin` on raw serial **1573**.
   - C#: `TouchpanelUI.SigChange.cs` prints them as `[IMG] TP-x remote=<bool> …`, but only
     while `imglog` is on (`PanelHealth.ImageLogEnabled`).
   - Only `roomListWithFloors.js` reports. The other image components don't.
2. Read the `[IMG]` lines:
   - `got` shows a URL that isn't the one the processor sent → the app rewrote it. Make sure
     the JS accepts that form.
   - `error` → the app refused it (certificate, scheme, or a wrong path such as a bare filename).
   - `timeout` → it never connected (network, port, or a router forward/hairpin).
   - `remote=` → whether the processor thinks the panel is remote. That decides which URL it
     builds.
3. From a PC on the LAN, check each URL directly with `curl` or a browser. `http://IP:80`
   refused while `:8080` works means the processor's http port is 8080.

## History (so nobody repeats it)

1527 Pontius, 2026-11-16 (PRO4 at 192.168.0.186, DDNS 1527pontius.ddns.net, http 8080, https 444):

1. Theory: iOS blocks http as mixed content. Tried https to the LAN IP → still blank.
2. Theory: certificate doesn't match. Tried the DDNS name locally (the router hairpins 444) → still blank.
3. Added `[IMG]` logging. Found the page runs from `file://`, and that every https image fails
   **even remotely**. "Remote works" had been the http :8080 fallback all along.
4. Logging the received string showed `ch5-img-auth://…`. Our JS had been turning it into
   `ENTRY.jpg`. That was the bug from the start. The original local URL
   (`http://LAN-IP:port`) was correct.
5. Passing `ch5-img-auth(s)://` through unchanged fixed it. Confirmed on the iPhone, Wi-Fi on
   and off, 2026-11-16.
