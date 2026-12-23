// End to end with a real Backspace: a Duplicacy repository on disk is
// imported with --apply, Backspace lists what was added, the imported backup
// runs and has a snapshot, and a second import adds nothing. Then the same
// with a Duplicacy Web Edition setup: the file Web Edition wrote for the unit
// tests, with this run's folders in it.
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
// Web Edition.
const fixture = path.join(import.meta.dirname, "..", "BackspaceImport.Tests", "Fixtures", "web");
const web = path.join(root, "home", ".duplicacy-web");
fs.cpSync(fixture, web, { recursive: true });
const setup = JSON.parse(fs.readFileSync(path.join(web, "duplicacy.json"), "utf8"));
const webStorages = { Local: path.join(root, "drive", "Duplicacy", "web"), Offsite: path.join(root, "offsite") };
for (const s of setup.storages) if (webStorages[s.name]) { s.url = webStorages[s.name]; fs.mkdirSync(s.url, { recursive: true }); }
setup.storages.find(s => s.name === "Bucket").url = "sftp://me@example.com/backups";
const folders = { docs: path.join(root, "web", "Documents"), work: path.join(root, "web", "Work") };
for (const folder of Object.values(folders)) {
  fs.mkdirSync(path.join(folder, "w-only"), { recursive: true });
  fs.writeFileSync(path.join(folder, "page.txt"), "keep me");
  fs.writeFileSync(path.join(folder, "draft.tmp"), "a draft");
  fs.writeFileSync(path.join(folder, "w-only", "part.txt"), "a part");
}
for (const r of setup.computers[0].repositories) { r.path = folders[r.id]; r.id = "web-" + r.id; } // "docs" exists from the first import
const nightly = setup.schedules.find(s => s.name === "Nightly");
const prune = nightly.jobs.find(j => j.type === "prune"); // for docs only: work has no rules
prune.storage = "Local";
prune.options = prune.options.replace("-a", "-id web-docs");
setup.schedules.find(s => s.name === "Work hours").days = "0010001"; // Friday and Monday
setup.schedules.find(s => s.name === "Work hours").frequency = 86400;
const written = JSON.stringify(setup, null, 4);
fs.writeFileSync(path.join(web, "duplicacy.json"), written);
const secrets = setup.storages.flatMap(s => Object.values(s.credentials)).concat(nightly.email_password);

const webPreview = run(tool, [web]);
check(webPreview.status === 0 && webPreview.stdout.includes("Nothing was changed"), "Web Edition: the preview changes nothing");
check(webPreview.stdout.includes("Storage «sftp://me@example.com/backups»: skipped") && webPreview.stdout.includes("email report is left out"), "Web Edition: the preview names what is left out");
const webApplied = run(tool, [web, "--apply", "--backspace", backspace], "1\n");
check(webApplied.status === 0, "Web Edition: --apply succeeds");
check(secrets.every(s => !(webPreview.stdout + webApplied.stdout + webApplied.stderr).includes(s)), "Web Edition: none of its encrypted passwords is printed");
const webListed = JSON.parse(run(backspace, ["--backups"], "").stdout);
const [docs, work] = ["docs", "work"].map(id => webListed.backups.find(b => b.sourcePaths[0] === folders[id]));
const placeOf = t => webListed.destinations.find(d => d.id === t.destinationId).pathOrSubpath;
check(docs && work && webListed.backups.length === 3, "Web Edition: both backups are added, the one to sftp isn't");
for (const b of [docs, work])
  check(b.targets.map(placeOf).join() === [path.join(root, "drive", "Backspace", "web"), webStorages.Offsite + " (Backspace)"].join(), `Web Edition: ${b.name} goes beside its storage and the one a copy job filled`);
check(docs.schedule.frequency === "Daily" && docs.schedule.timeOfDay === "21:30:00", "Web Edition: docs runs daily at 21:30");
check(work.schedule.frequency === "Weekly" && work.schedule.weeklyDaysBitmask === 34 && work.schedule.timeOfDay === "00:00:00", "Web Edition: work runs on Monday and Friday at midnight");
check(docs.keepPolicy === "0:1800 7:30 1:7" && docs.threads === 8, "Web Edition: docs has its prune rules and threads");
check(webApplied.stdout.includes("Choose 1 or 2") && work.keepPolicy === "", "Web Edition: asked, and told to keep everything, work has no cleanup rules");
check(work.filtersText.includes("# was: -w-only/") && !work.filtersText.includes(".tmp"), "Web Edition: work has its own filters");
check(run(backspace, ["--run", docs.name]).status === 0, "Web Edition: docs runs");
const lists = JSON.parse(run(backspace, ["--snapshots", docs.name], "").stdout).lists;
check(lists.length === 2 && lists.every(l => l.snapshots?.length === 1), "Web Edition: docs has a snapshot at both destinations");
const webRestored = path.join(root, "restored-web");
check(run(backspace, ["--restore", docs.name, "--to", webRestored], "").status === 0, "Web Edition: docs restores");
const got = fs.readdirSync(webRestored, { recursive: true }).map(f => path.basename(f.toString()));
check(got.includes("page.txt") && got.includes("part.txt") && !got.includes("draft.tmp"), "Web Edition: it holds what its filters keep");
check(fs.readFileSync(path.join(web, "duplicacy.json"), "utf8") === written && Object.values(webStorages).every(s => fs.readdirSync(s).length === 0), "Web Edition: its setup and storages were not touched");
const webAgain = run(tool, [web, "--apply", "--backspace", backspace]);
check(webAgain.status === 0 && JSON.parse(run(backspace, ["--backups"], "").stdout).backups.length === 3, "Web Edition: a second --apply adds nothing");
console.log("\nAll end-to-end checks passed.");
