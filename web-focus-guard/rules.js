const defaultBlacklist = ['treehole.pku.edu.cn'];

function parseBlacklistRule(value) {
  if (typeof value !== 'string') return null;

  const entry = value.trim();
  if (!entry || /[\s\\]/u.test(entry)) return null;

  try {
    if (/^https?:\/\//i.test(entry)) {
      const url = new URL(entry);
      if (url.username || url.password) return null;

      return { text: url.href, url };
    }

    const includesSubdomains = entry.startsWith('*.');
    const domain = includesSubdomains ? entry.slice(2) : entry;
    if (!/^[\p{L}\p{N}.-]+$/u.test(domain)) return null;

    const host = new URL('https://' + domain).hostname.replace(/\.$/, '');
    if (!/^[a-z0-9-]+(?:\.[a-z0-9-]+)*$/.test(host)) return null;

    return { text: (includesSubdomains ? '*.' : '') + host, host, includesSubdomains };
  } catch {
    return null;
  }
}

function matchesBlacklist(address, rules) {
  if (!address || rules.length === 0) return false;

  let url;
  try {
    url = new URL(address);
  } catch {
    return false;
  }
  if (url.protocol !== 'http:' && url.protocol !== 'https:') return false;

  const host = url.hostname.replace(/\.$/, '');
  return rules.some(rule => {
    if (rule.url) {
      return url.origin === rule.url.origin &&
        url.pathname === rule.url.pathname &&
        (!rule.url.search || url.search === rule.url.search) &&
        (!rule.url.hash || url.hash === rule.url.hash);
    }

    return host === rule.host ||
      (rule.includesSubdomains && host.endsWith('.' + rule.host));
  });
}
