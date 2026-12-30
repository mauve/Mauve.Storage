// Mauve.Cli documentation site customizations: version picker, preview banner and llms.txt link.
// Each version folder contains versions.json written by the publish step:
// { "folder": "", "version": "1.1.0", "latest": "1.1.0", "versions": ["main", "1.1.0", ...] }
// "folder" is "" for the root mirror of the latest release.

export default {
  iconLinks: [
    { icon: 'github', href: 'https://github.com/mauve/Mauve.Storage', title: 'GitHub' }
  ],
  start: () => {
    setupVersioning();
  }
};

async function setupVersioning() {
  const relMeta = document.querySelector('meta[name="docfx:rel"]');
  const versionRoot = new URL((relMeta && relMeta.content) || './', window.location.href);
  addLlmsLink(versionRoot);

  let info;
  try {
    const response = await fetch(new URL('versions.json', versionRoot));
    if (!response.ok) {
      return;
    }
    info = await response.json();
  } catch {
    return;
  }

  const siteRoot = info.folder ? new URL('../', versionRoot) : versionRoot;
  const page = window.location.href.startsWith(versionRoot.href)
    ? window.location.href.substring(versionRoot.href.length)
    : '';
  addPicker(info, siteRoot, page);
  addBanner(info, siteRoot);
}

function addLlmsLink(versionRoot) {
  const footer = document.querySelector('footer .flex-fill') ?? document.querySelector('footer');
  if (!footer) {
    return;
  }
  const link = document.createElement('a');
  link.href = new URL('llms.txt', versionRoot).href;
  link.textContent = 'llms.txt';
  link.title = 'Documentation index for AI agents';
  footer.append(' · ', link);
}

function addPicker(info, siteRoot, page) {
  const navbar = document.querySelector('header nav .container-xxl') ?? document.querySelector('header nav');
  if (!navbar || !Array.isArray(info.versions) || info.versions.length === 0) {
    return;
  }

  const select = document.createElement('select');
  select.className = 'form-select form-select-sm ms-2';
  select.style.width = 'auto';
  select.setAttribute('aria-label', 'Documentation version');
  if (info.latest) {
    select.appendChild(new Option(`latest (${info.latest})`, 'latest'));
  }
  for (const version of info.versions) {
    select.appendChild(new Option(version === 'main' ? 'main (preview)' : version, version));
  }
  select.value = info.folder || 'latest';

  select.addEventListener('change', async () => {
    const versionRoot = new URL(`${select.value}/`, siteRoot);
    const target = new URL(page, versionRoot);
    try {
      const response = await fetch(target, { method: 'HEAD' });
      window.location.href = response.ok ? target.href : versionRoot.href;
    } catch {
      window.location.href = versionRoot.href;
    }
  });

  navbar.appendChild(select);
}

function addBanner(info, siteRoot) {
  const isPreview = info.version === 'main';
  const isPrerelease = !isPreview && typeof info.version === 'string' && info.version.includes('-');
  const isLatest = info.version === info.latest;
  if (!isPreview && !isPrerelease && isLatest) {
    return;
  }

  const article = document.querySelector('main article') ?? document.querySelector('main');
  if (!article) {
    return;
  }

  const banner = document.createElement('div');
  banner.className = 'alert alert-warning';
  banner.setAttribute('role', 'note');
  if (isLatest) {
    // Before the first (stable) release, "latest" itself is a preview or prerelease.
    banner.append(isPreview
      ? 'No release has been published yet; this documentation describes unreleased changes on the main branch.'
      : `No stable release has been published yet; this documentation describes prerelease ${info.version}.`);
  } else {
    const description = isPreview
      ? 'unreleased changes on the main branch'
      : isPrerelease ? `prerelease ${info.version}` : `version ${info.version}`;
    banner.append(`You are viewing documentation for ${description}. `);
    if (info.latest) {
      const link = document.createElement('a');
      link.href = new URL('latest/', siteRoot).href;
      link.textContent = `See the latest release (${info.latest}).`;
      banner.append(link);
    }
  }
  article.prepend(banner);
}
