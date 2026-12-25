#!/usr/bin/env python3
import json, pathlib, re, shutil, sys

here = pathlib.Path(__file__).parent
out = pathlib.Path(sys.argv[1]) if len(sys.argv) > 1 else here.parent / "artifacts" / "site"
base = "https://sevdalone.github.io/peekbus/"
repo = "https://github.com/sevdalone/peekbus"
files = {"Mac": "Peekbus-osx-arm64.zip", "Windows": "Peekbus-win-x64.zip", "Linux": "Peekbus-linux-x64.tar.gz"}
links = {name: f"{repo}/releases/latest/download/{file}" for name, file in files.items()}
menu = [("resend-dead-letters-azure-service-bus.html", "Resend dead letters"), ("service-bus-explorer-mac.html", "Service Bus on Mac"), ("rabbitmq-dead-letter-queue-gui.html", "RabbitMQ"), ("compare.html", "Compare")]
icon = re.search(r"<g clip-path.*</g>", (here.parent / "design/icon/peekbus.svg").read_text()).group().replace("url(#tile)", "url(#t)")
logo = f'<svg viewBox="100 100 824 824" aria-hidden="true"><defs><clipPath id="t"><rect x="100" y="100" width="824" height="824" rx="186"/></clipPath></defs>{icon}</svg>'
downloads = '<ul class="downloads">' + "".join(f'<li><a href="{url}">Download for {name}</a></li>' for name, url in links.items()) + "</ul>"
first = {"Mac": "Open Peekbus once, then choose <strong>Open Anyway</strong> in System Settings, Privacy &amp; Security.", "Windows": "Run <code>Peekbus.exe</code>, choose <strong>More info</strong>, then <strong>Run anyway</strong>.", "Linux": "Run <code>./Peekbus</code>."}
needs = {"Mac": "Mac with Apple silicon", "Windows": "Windows, 64-bit", "Linux": "Linux, 64-bit"}
install = '<div class="table"><table><thead><tr><th scope="col">System</th><th scope="col">Download</th><th scope="col">First start</th></tr></thead><tbody>' + "".join(f'<tr><th scope="row">{needs[n]}</th><td><a href="{links[n]}">{files[n]}</a></td><td>{first[n]}</td></tr>' for n in files) + "</tbody></table></div>"


def picture(match, eager):
    name, width, height, alt = match.groups()
    close = {"workbench": ("message", 414, 630), "resend": ("review", 414, 480), "rabbit": ("review-rabbit", 414, 480), "rabbit-close": ("review-rabbit", 414, 480)}.get(name)
    small = "" if close is None else (f'<source media="(max-width:700px) and (prefers-color-scheme:dark)" srcset="img/{close[0]}-dark.webp" width="{close[1]}" height="{close[2]}">'
                                      f'<source media="(max-width:700px)" srcset="img/{close[0]}-light.webp" width="{close[1]}" height="{close[2]}">')
    load = 'fetchpriority="high"' if eager else 'loading="lazy" decoding="async"'
    return (f'<figure class="shot"><picture>{small}<source media="(prefers-color-scheme:dark)" srcset="img/{name}-dark.webp">'
            f'<img src="img/{name}-light.webp" width="{width}" height="{height}" alt="{alt}" {load}></picture></figure>')


def render(path):
    head, body = path.read_text().split("\n---\n", 1)
    facts = dict(line.split(": ", 1) for line in head.splitlines())
    is_home = path.name == "index.html"
    seen = iter([True])
    body = re.sub(r"\{\{shot (\S+) (\d+) (\d+) (.*?)\}\}", lambda m: picture(m, next(seen, False)), body)
    body = body.replace("{{downloads}}", downloads).replace("{{install}}", install).replace("{{mac}}", links["Mac"])
    address = base + ("" if is_home else path.name)
    app = {"@context": "https://schema.org", "@type": "SoftwareApplication", "name": "Peekbus", "description": facts["description"], "url": base, "applicationCategory": "DeveloperApplication", "operatingSystem": "Windows, macOS, Linux", "license": "https://opensource.org/license/mit", "downloadUrl": f"{repo}/releases/latest", "screenshot": f"{base}img/workbench-light.webp", "sameAs": repo, "offers": {"@type": "Offer", "price": "0", "priceCurrency": "USD"}}
    trail = {"@context": "https://schema.org", "@type": "BreadcrumbList", "itemListElement": [{"@type": "ListItem", "position": 1, "name": "Peekbus", "item": base}, {"@type": "ListItem", "position": 2, "name": facts["title"], "item": address}]}
    nav = "".join(f'<a href="{to}"{" aria-current=page" if to == path.name else ""}>{text}</a>' for to, text in menu)
    main = f'<main id="main">{body}</main>' if is_home else f'<main id="main"><article class="article">{body}</article></main><section class="get"><div class="wrap"><h2>Try Peekbus, it’s free</h2>{downloads}</div></section>'
    page = f'''<!doctype html>
<html lang="en">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1">
<title>{facts["title"]}</title>
<meta name="description" content="{facts["description"]}">
<link rel="canonical" href="{address}">
<meta property="og:type" content="website"><meta property="og:site_name" content="Peekbus"><meta property="og:title" content="{facts["title"]}"><meta property="og:description" content="{facts["description"]}"><meta property="og:url" content="{address}"><meta property="og:image" content="{base}img/card.png"><meta name="twitter:card" content="summary_large_image">
<meta name="theme-color" content="#0a5a9e" media="(prefers-color-scheme:light)"><meta name="theme-color" content="#0b3d69" media="(prefers-color-scheme:dark)">
<link rel="icon" href="icon.svg" type="image/svg+xml">
<link rel="preload" href="fonts/instrument-sans-latin.woff2" as="font" type="font/woff2" crossorigin>
<link rel="stylesheet" href="style.css">
<script type="application/ld+json">{json.dumps(app if is_home else trail, ensure_ascii=False)}</script>
</head>
<body>
<a class="skip" href="#main">Skip to content</a>
<header class="top"><div class="wrap"><a class="brand" href="./">{logo}Peekbus</a><nav aria-label="Main">{nav}<a href="{repo}">GitHub</a></nav></div></header>
{main}
<footer><div class="wrap"><nav aria-label="More"><a href="{repo}/blob/main/docs/MANUAL.md">Manual</a><a href="{repo}/blob/main/docs/RELEASE_NOTES.md">Release notes</a><a href="{repo}/issues/new">Report a problem</a><a href="{repo}">Source code</a></nav><p>MIT license. Not affiliated with or endorsed by Microsoft or the makers of RabbitMQ. This site sets no cookies and has no tracking.</p></div></footer>
</body>
</html>
'''
    (out / path.name).write_text(page)
    return facts, address


shutil.rmtree(out, ignore_errors=True)
shutil.copytree(here / "static", out)
pages = [render(p) for p in sorted((here / "pages").glob("*.html"), key=lambda p: (p.name != "index.html", p.name))]
(out / "icon.svg").write_text((here.parent / "design/icon/peekbus-small.svg").read_text())
(out / "sitemap.xml").write_text('<?xml version="1.0" encoding="UTF-8"?>\n<urlset xmlns="http://www.sitemaps.org/schemas/sitemap/0.9">\n' + "".join(f"<url><loc>{a}</loc></url>\n" for _, a in pages) + "</urlset>\n")
(out / "llms.txt").write_text(f"# Peekbus\n\n> {pages[0][0]['description']}\n\n" + "".join(f"- [{f['title']}]({a}): {f['description']}\n" for f, a in pages) + f"- [Manual]({repo}/blob/main/docs/MANUAL.md): every feature and limit\n- [Source code]({repo})\n")
