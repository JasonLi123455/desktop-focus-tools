importScripts('rules.js');

let settingsPromise;

function getSettings() {
  if (!settingsPromise) {
    settingsPromise = chrome.storage.local.get({
      enabled: false,
      blacklist: defaultBlacklist
    }).then(({ enabled, blacklist }) => ({
      enabled: enabled === true,
      rules: (Array.isArray(blacklist) ? blacklist : defaultBlacklist)
        .map(parseBlacklistRule)
        .filter(Boolean)
    })).catch(error => {
      settingsPromise = undefined;
      throw error;
    });
  }
  return settingsPromise;
}

function reportError(error) {
  // A concurrent navigation event or the user may have closed the tab.
  if (!error.message?.startsWith('No tab with id:')) {
    console.warn('无法检查或关闭标签页', error);
  }
}

async function closeBlockedTab(candidate) {
  if (!Number.isInteger(candidate.id) || candidate.id < 0) return;

  const settings = await getSettings();
  if (!settings.enabled ||
      !matchesBlacklist(candidate.pendingUrl || candidate.url, settings.rules)) return;

  // Check the current URL again because the tab may have navigated since the event.
  const tab = await chrome.tabs.get(candidate.id);
  const current = await getSettings();
  if (current.enabled && matchesBlacklist(tab.pendingUrl || tab.url, current.rules)) {
    await chrome.tabs.remove(tab.id);
  }
}

async function closeOpenBlockedTabs() {
  if (!(await getSettings()).enabled) return;

  const tabs = await chrome.tabs.query({});
  await Promise.all(tabs.map(tab => closeBlockedTab(tab).catch(reportError)));
}

chrome.webNavigation.onBeforeNavigate.addListener(({ tabId, frameId, url }) => {
  if (frameId === 0) {
    void closeBlockedTab({ id: tabId, pendingUrl: url }).catch(reportError);
  }
}, { url: [{ schemes: ['http', 'https'] }] });

chrome.tabs.onUpdated.addListener((_tabId, change, tab) => {
  if (change.url || change.status === 'loading') {
    void closeBlockedTab(tab).catch(reportError);
  }
});

chrome.tabs.onCreated.addListener(tab => {
  void closeBlockedTab(tab).catch(reportError);
});

chrome.tabs.onReplaced.addListener(tabId => {
  void chrome.tabs.get(tabId).then(closeBlockedTab).catch(reportError);
});

chrome.runtime.onStartup.addListener(() => {
  void closeOpenBlockedTabs().catch(reportError);
});

chrome.runtime.onInstalled.addListener(() => {
  void closeOpenBlockedTabs().catch(reportError);
});

chrome.storage.onChanged.addListener((changes, area) => {
  if (area !== 'local' || (!changes.enabled && !changes.blacklist)) return;

  settingsPromise = undefined;
  if (changes.enabled?.newValue === true || changes.blacklist) {
    void closeOpenBlockedTabs().catch(reportError);
  }
});
