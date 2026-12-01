// Fixed commands only. No supplied source, URL, route, native address or driving action.
// Native code prefixes this expression with (command, loopbackPort, nonce).
(command, port, token, owner, encodedDetails) => {
  const report = {schema: 'lmu.context.bridge.v2', token, command,
    href: location.href, readyState: document.readyState,
    inGame: navigator.userAgent.includes('cohtml'), error: null};
  const keys = ['lm.event.mode', 'lmu.event.metadata', 'lm.navBackToMainMenuState', 'lmu.server.details'];
  const transactionKey = '__lmuPowerPackContextV1';
  const menu = () => location.origin === 'http://127.0.0.1:6397'
    && location.pathname === '/start/index.html'
    && location.hash.startsWith('#/main-menu/');
  try {
    if (!report.inGame || document.readyState !== 'complete')
      throw new Error('Game UI is not ready');
    if (command !== 1 && !menu()) throw new Error('Mutation requires the idle menu route');
    if (command === 5) {
      if (window[transactionKey]) throw new Error('A context transaction is pending');
      location.hash = '#/main-menu/home';
      report.homeRequested = true;
    } else if (command === 2) {
      // LMU's shipped Coherent environment does not provide browser atob(). The
      // payload is ASCII JSON (serializers escape Unicode), never executable source.
      const alphabet = 'ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/';
      let bits = 0, value = 0, decoded = '';
      for (const character of encodedDetails) {
        if (character === '=') break;
        const digit = alphabet.indexOf(character);
        if (digit < 0) throw new Error('Invalid details encoding');
        value = (value << 6) | digit;
        bits += 6;
        if (bits >= 8) {
          bits -= 8;
          decoded += String.fromCharCode((value >> bits) & 255);
          value &= (1 << bits) - 1;
        }
      }
      const details = JSON.parse(decoded);
      if (!details || !details.settings || !details.settings.tires)
        throw new Error('Missing preset loading details');
      const current = sessionStorage.getItem(keys[0]);
      if (current !== null && current !== 'quick-race')
        throw new Error('Refusing to replace another event mode');
      let transaction = window[transactionKey];
      if (transaction && transaction.token !== owner)
        throw new Error('Another context transaction owns the UI');
      if (!transaction) {
        transaction = {token: owner, previous: keys.map(key => sessionStorage.getItem(key)),
          written: ['quick-race', JSON.stringify({eventType: 'quick-race'}),
            JSON.stringify({name: 'quick-race'}), JSON.stringify(details)]};
        Object.defineProperty(window, transactionKey, {value: transaction, configurable: true});
      }
      try {
        keys.forEach((key, i) => sessionStorage.setItem(key, transaction.written[i]));
      } catch (error) {
        keys.forEach((key, i) => transaction.previous[i] === null
          ? sessionStorage.removeItem(key) : sessionStorage.setItem(key, transaction.previous[i]));
        delete window[transactionKey];
        throw error;
      }
      report.prepared = keys.every((key, i) => sessionStorage.getItem(key) === transaction.written[i]);
    } else if (command === 3 || command === 4) {
      const transaction = window[transactionKey];
      if (!transaction || transaction.token !== owner)
        throw new Error('No matching context transaction to restore');
      // Never overwrite subsequent changes made by the official UI/player.
      if (!keys.every((key, i) => sessionStorage.getItem(key) === transaction.written[i]))
        throw new Error('Context changed since preparation; refusing to overwrite it');
      if (command === 3) {
        keys.forEach((key, i) => transaction.previous[i] === null
          ? sessionStorage.removeItem(key) : sessionStorage.setItem(key, transaction.previous[i]));
        report.restored = keys.every((key, i) => sessionStorage.getItem(key) === transaction.previous[i]);
      } else {
        report.committed = true;
      }
      delete window[transactionKey];
    } else if (command !== 1) {
      throw new Error('Unknown fixed command');
    }
    report.eventMode = sessionStorage.getItem(keys[0]);
    report.eventMetadata = sessionStorage.getItem(keys[1]);
    report.navBack = sessionStorage.getItem(keys[2]);
    report.serverDetails = sessionStorage.getItem(keys[3]);
    report.transactionPending = Boolean(window[transactionKey]);
    report.transactionOwner = window[transactionKey] ? window[transactionKey].token : null;
    // Semantic DOM observation only. No click, focus, pointer coordinates or OCR.
    report.driveAvailable = Array.from(document.querySelectorAll('button')).some(button =>
      !button.disabled && button.getClientRects().length > 0
      && ['Start driving', '开始驾驶'].includes(button.textContent.trim()));
  } catch (error) {
    report.error = String(error);
  }
  fetch('http://127.0.0.1:' + port + '/lmu-context', {
    method: 'POST', headers: {'Content-Type': 'text/plain'}, body: JSON.stringify(report)
  }).catch(() => {});
}
