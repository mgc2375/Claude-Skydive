const { chromium } = require('playwright');
(async () => {
  const b = await chromium.launch();
  const p = await b.newPage({ viewport: { width: 1920, height: 1080 }, deviceScaleFactor: 1 });
  await p.goto('file://' + __dirname + '/screen.html');
  const box = async sel => { const r = await p.locator(sel).boundingBox(); return [Math.round(r.x), Math.round(r.y), Math.round(r.width), Math.round(r.height)]; };
  const truth = {};
  for (const [k, s] of Object.entries({ cancel: '#cancel', yes: '#yes', tagD14: '#tagD14', warn: '#warn', fire: '#fire', door: '#door', dialog: '#dialog' })) truth[k] = await box(s);
  await p.screenshot({ path: __dirname + '/a.png' });
  await p.evaluate(() => { document.getElementById('dialog').remove(); document.getElementById('fire').textContent = 'FD60'; });
  await p.screenshot({ path: __dirname + '/b.png' });
  require('fs').writeFileSync(__dirname + '/truth.json', JSON.stringify(truth, null, 1));
  await b.close();
})();
