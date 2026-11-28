import fs from 'node:fs';
import path from 'node:path';
import process from 'node:process';

// Inspect metadata only. Do not read the contents of profiles, vaults or media.
const root = fs.realpathSync(process.argv[2] || '.');
const startedUtc = new Date().toISOString();
const groups = new Map();
const errors = new Map();
let linksSkipped = 0;
let hardLinkEntries = 0;
let sharedOutsideOrInside = 0;
const safeNumber = value => Number(value);

function account(groupName, file, identity) {
  let group = groups.get(groupName);
  if (!group) {
    group = { logicalBytes: 0, allocatedBytes: 0, files: 0, identities: new Set() };
    groups.set(groupName, group);
  }
  group.files++;
  group.logicalBytes += safeNumber(file.size);
  if (identity && group.identities.has(identity)) return;
  if (identity) group.identities.add(identity);
  group.allocatedBytes += safeNumber(file.blocks * 512n);
}

function walk(folder, parts) {
  let entries;
  try { entries = fs.readdirSync(folder, { withFileTypes: true }); }
  catch (err) { errors.set(err.code, (errors.get(err.code) || 0) + 1); return; }
  for (const entry of entries) {
    if (entry.isSymbolicLink()) { linksSkipped++; continue; }
    const absolute = path.join(folder, entry.name);
    if (entry.isDirectory()) { walk(absolute, [...parts, entry.name]); continue; }
    if (!entry.isFile()) continue;
    try {
      const file = fs.lstatSync(absolute, { bigint: true });
      if (!file.isFile()) continue;
      const identity = file.nlink > 1n ? file.dev + ':' + file.ino : null;
      if (identity) { hardLinkEntries++; sharedOutsideOrInside += safeNumber(file.size); }
      account('.', file, identity);
      account(parts[0] || '(root files)', file, identity);
      if (parts[0] === 'artifacts' && parts.length > 1) account(parts.slice(0, 2).join('/'), file, identity);
    } catch (err) { errors.set(err.code, (errors.get(err.code) || 0) + 1); }
  }
}

walk(root, []);
const summary = value => ({ files: value.files, logicalBytes: value.logicalBytes, allocatedBytes: value.allocatedBytes });
const breakdown = Object.fromEntries([...groups].filter(([key]) => key !== '.')
  .sort((a, b) => b[1].logicalBytes - a[1].logicalBytes).map(([key, value]) => [key, summary(value)]));
const disk = fs.statfsSync(root, { bigint: true });
process.stdout.write(JSON.stringify({
  startedUtc, finishedUtc: new Date().toISOString(), ...summary(groups.get('.') || { files: 0, logicalBytes: 0, allocatedBytes: 0 }),
  allocatedBytesDefinition: 'File allocation reported by the filesystem, counting each file identity once per group; excludes directories, metadata and VM image overhead.',
  linksSkipped, hardLinkEntries, logicalBytesInMultiplyLinkedFiles: sharedOutsideOrInside,
  unreadable: Object.fromEntries(errors), volumeFreeBytesAtEnd: safeNumber(disk.bavail * disk.bsize), groups: breakdown,
}, null, 2) + '\n');
