// End to end with a real Backspace: a Duplicacy repository on disk is
// imported with --apply, Backspace lists what was added, the imported backup
// runs and has a snapshot, and a second import adds nothing.
// Usage: node tests/e2e/run.mjs <backspace-import program> <Backspace program>
import { execFileSync, spawnSync } from "node:child_process";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";

const [tool, backspace] = process.argv.slice(2);
if (!tool || !backspace) throw new Error("usage: run.mjs <backspace-import> <Backspace>");
const root = fs.mkdtempSync(path.join(os.tmpdir(), "bsi-e2e-"));
const source = path.join(root, "Documents");
const repo = path.join(root, "duplicacy", "docs");
const storage = path.join(root, "drive", "Duplicacy", "docs");
fs.mkdirSync(path.join(source, "cache"), { recursive: true });
fs.writeFileSync(path.join(source, "letter.txt"), "keep me");
fs.writeFileSync(path.join(source, "draft.tmp"), "left out");
fs.writeFileSync(path.join(source, "cache", "blob.bin"), "left out");
fs.mkdirSync(path.join(repo, ".duplicacy"), { recursive: true });
fs.mkdirSync(storage, { recursive: true });
fs.writeFileSync(path.join(repo, ".duplicacy", "preferences"), JSON.stringify([
  { name: "default", id: "docs", repository: source, storage, encrypted: false },
]));
fs.writeFileSync(path.join(repo, ".duplicacy", "filters"), "e:(?i)\\.tmp$\ne:^cache/\n");

function run(file, args, input = "") {
  const r = spawnSync(file, args, { input, encoding: "utf8", timeout: 10 * 60 * 1000 });
  console.log(`$ ${path.basename(file)} ${args.join(" ")}\n${r.stdout}${r.stderr}exit code ${r.status}\n`);
  return r;
}
function check(ok, what) { if (!ok) { console.error("FAILED: " + what); process.exit(1); } console.log("ok: " + what); }

const preview = run(tool, [repo]);
check(preview.status === 0 && preview.stdout.includes("Nothing was changed"), "the preview changes nothing");
check(JSON.parse(run(backspace, ["--backups"], "").stdout).backups.length === 0, "Backspace has no backup before --apply");

const applied = run(tool, [repo, "--apply", "--backspace", backspace]);
check(applied.status === 0, "--apply succeeds");
const listed = JSON.parse(run(backspace, ["--backups"], "").stdout);
const dest = listed.destinations.find(d => d.pathOrSubpath === path.join(root, "drive", "Backspace", "docs"));
check(dest, "the destination is beside Duplicacy's storage, never inside it");
const backup = listed.backups.find(b => b.name === "docs");
check(backup && backup.sourcePaths[0] === source, "the backup backs up the repository's folder");
check(backup.targets[0].destinationId === dest.id, "the backup goes to that destination");
check(backup.filtersText.includes("*.tmp") && backup.filtersText.includes("# was: e:(?i)\\.tmp$"), "the filters are restic rules naming the lines they came from");

const ran = run(backspace, ["--run", "docs"]);
check(ran.status === 0, "the imported backup runs");
const snapshots = JSON.parse(run(backspace, ["--snapshots", "docs"], "").stdout);
check(snapshots.lists[0].snapshots.length === 1, "it made one snapshot");
const restored = path.join(root, "restored");
const restore = run(backspace, ["--restore", "docs", "--to", restored], "");
check(restore.status === 0, "it restores");
const files = fs.readdirSync(restored, { recursive: true }).map(f => f.toString().replaceAll("\\", "/"));
check(files.some(f => f.endsWith("letter.txt")), "letter.txt was backed up");
check(!files.some(f => f.endsWith("draft.tmp") || f.endsWith("blob.bin")), "the filtered files were left out, as in Duplicacy");
check(fs.readdirSync(storage).length === 0, "Duplicacy's storage folder was not touched");

const again = run(tool, [repo, "--apply", "--backspace", backspace]);
check(again.status === 0 && again.stdout.includes("already in Backspace"), "a second --apply keeps what exists");
const after = JSON.parse(run(backspace, ["--backups"], "").stdout);
check(after.backups.length === 1 && after.destinations.length === 1, "and adds nothing");
console.log("\nAll end-to-end checks passed.");
