const { test } = require('node:test');
const assert = require('node:assert/strict');
const { readFileSync } = require('node:fs');
const { join } = require('node:path');
const vm = require('node:vm');

// Load the same classic script as the extension, without accessing a browser.
const context = { URL };
vm.runInNewContext(readFileSync(join(__dirname, '../web-focus-guard/rules.js'), 'utf8'), context);
const { parseBlacklistRule: parse, matchesBlacklist: match } = context;

test('域名忽略大小写和末尾的点，只匹配完整主机名', () => {
  const rules = [parse('  EXAMPLE.org. ')];
  assert.ok(match('http://example.org/news', rules));
  assert.ok(!match('https://www.example.org/news', rules));
  assert.ok(!match('https://fakeexample.org', rules));
});

test('通配符匹配根域和多级子域，不能跨域名边界', () => {
  const rules = [parse('*.example.org')];
  assert.ok(match('https://example.org', rules));
  assert.ok(match('https://a.b.example.org', rules));
  assert.ok(!match('https://badexample.org', rules));
  assert.ok(!match('https://example.org.test', rules));
});

test('完整网址要求协议、端口、路径一致，可省略查询和锚点', () => {
  const rules = [parse('https://example.org:8443/watch')];
  assert.ok(match('https://example.org:8443/watch?q=1#top', rules));
  assert.ok(!match('http://example.org:8443/watch', rules));
  assert.ok(!match('https://example.org/watch', rules));
  assert.ok(!match('https://example.org:8443/watch/2', rules));
});

test('指定的查询与锚点也要匹配', () => {
  const rules = [parse('https://example.org/?q=1#top')];
  assert.ok(match('https://example.org/?q=1#top', rules));
  assert.ok(!match('https://example.org/?q=2#top', rules));
  assert.ok(!match('https://example.org/?q=1', rules));
});

test('忽略无效规则、非网页地址和空列表', () => {
  for (const rule of ['', 'two words', 'https://user@example.org/', 'file:///test', null]) {
    assert.equal(parse(rule), null);
  }
  for (const url of ['about:blank', 'edge://extensions', 'ftp://example.org', 'broken']) {
    assert.ok(!match(url, [parse('example.org')]));
  }
  assert.ok(!match('https://example.org', []));
});
