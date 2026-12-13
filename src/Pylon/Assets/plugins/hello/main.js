// Pylon example plugin: proves that start/stop works and shows what the host passes in.
// A plugin only reads and reports. Anything that changes the system goes through Pylon.
console.log(`plugin ${process.env.PYLON_PLUGIN_ID} started (node ${process.version}, pid ${process.pid})`);
console.log(`data dir: ${process.env.PYLON_PLUGIN_DATA_DIR}`);

let ticks = 0;
const timer = setInterval(() => console.log(`alive #${++ticks}`), 10_000);

// Pylon keeps stdin open; when it closes, Pylon is gone and we should exit too.
process.stdin.resume();
process.stdin.on('end', () => process.exit(0));
process.on('SIGTERM', () => { clearInterval(timer); process.exit(0); });
