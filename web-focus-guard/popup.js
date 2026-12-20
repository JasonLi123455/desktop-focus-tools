const toggle = document.getElementById('enabled');
const state = document.getElementById('state');
const form = document.getElementById('blacklist-form');
const blacklistInput = document.getElementById('blacklist');
const saveButton = document.getElementById('save');
const saveStatus = document.getElementById('save-status');
const errorMessage = document.getElementById('error');

function showSetting(enabled) {
  toggle.checked = enabled;
  state.textContent = enabled ? '已开启' : '已关闭';
}

function showError(message) {
  errorMessage.textContent = message;
  errorMessage.hidden = !message;
}

toggle.addEventListener('change', async () => {
  const enabled = toggle.checked;
  showError('');
  toggle.disabled = true;

  try {
    await chrome.storage.local.set({ enabled });
    showSetting(enabled);
  } catch {
    showSetting(!enabled);
    showError('开关保存失败，请再试一次。');
  } finally {
    toggle.disabled = false;
  }
});

blacklistInput.addEventListener('input', () => {
  saveStatus.textContent = '';
  showError('');
});

form.addEventListener('submit', async event => {
  event.preventDefault();
  showError('');
  saveStatus.textContent = '';

  const blacklist = new Set();
  const lines = blacklistInput.value.split(/\r?\n/);
  for (const [index, line] of lines.entries()) {
    if (!line.trim()) continue;
    const rule = parseBlacklistRule(line);
    if (!rule) {
      showError('第 ' + (index + 1) + ' 行的网址格式无效，请修改后保存。');
      return;
    }
    blacklist.add(rule.text);
  }

  saveButton.disabled = true;
  blacklistInput.disabled = true;
  try {
    const entries = [...blacklist];
    await chrome.storage.local.set({ blacklist: entries });
    blacklistInput.value = entries.join('\n');
    saveStatus.textContent = '已保存 ' + entries.length + ' 条规则';
  } catch {
    showError('黑名单保存失败，请再试一次。');
  } finally {
    saveButton.disabled = false;
    blacklistInput.disabled = false;
  }
});

async function loadSettings() {
  try {
    const { enabled, blacklist } = await chrome.storage.local.get({
      enabled: false,
      blacklist: defaultBlacklist
    });
    showSetting(enabled === true);
    blacklistInput.value = (Array.isArray(blacklist) ? blacklist : defaultBlacklist).join('\n');
    toggle.disabled = false;
    blacklistInput.disabled = false;
    saveButton.disabled = false;
  } catch {
    state.textContent = '无法读取设置';
    showError('请重新打开扩展面板后再试。');
  }
}

void loadSettings();
