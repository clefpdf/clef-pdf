#!/usr/bin/env python3
"""Looks for personal data: home directories, mail addresses, GitHub accounts, and names of the person and the computer that run this.

    python3 scripts/check-personal-data.py                 all files that git tracks or would add
    python3 scripts/check-personal-data.py DIR_OR_FILE...  for example an unpacked package

Binary files are searched too, also for UTF-16 text. Prints file and kind of each find, and the text itself only for paths, accounts and mail
addresses. Exit code 1 when something was found.
"""
import getpass
import os
import re
import socket
import subprocess
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))

# Accounts of the projects that this one uses or names. Any other GitHub account may be somebody's own.
ALLOWED_ACCOUNTS = {b"clefpdf", b"stave-lang", b"harfbuzz", b"mozilla", b"py-pdf", b"qpdf"}
ACCOUNT = re.compile(rb"(?i)github(?:usercontent)?\.com[/:]([A-Za-z0-9][A-Za-z0-9-]*)")
# Published by their owners in fonts and licence texts that must be passed on unchanged, and addresses that belong to nobody.
ALLOWED_MAIL = re.compile(rb"(?i)^(team@latofonts\.com|[\w.+-]+@([\w-]+\.)*example\.(com|org|net))$")
# Placeholders in tests and comments, and the account of GitHub's runners.
ALLOWED_HOME = {b"me", b"user", b"runner", b"name", b"you"}

HOME = re.compile(rb"(?:/Users/|/home/|[A-Za-z]:\\+Users\\+)([A-Za-z0-9][A-Za-z0-9._-]*)")
# Used only around each @: searching whole files for them takes minutes for a .NET runtime.
MAIL = re.compile(rb"[A-Za-z0-9][A-Za-z0-9._%+-]*@[A-Za-z0-9][A-Za-z0-9-]*(?:\.[A-Za-z0-9-]+)*\.[A-Za-z]{2,}\b")
# In binary files random bytes look like short addresses.
MAIL_IN_BINARY = re.compile(rb"[A-Za-z0-9][A-Za-z0-9._%+-]{2,}@[A-Za-z0-9][A-Za-z0-9-]{2,}(?:\.[A-Za-z0-9-]+)*\.(?:com|org|net|edu|io|dev|eu|de|pl|ru|uk|fr)\b")


def output(*command):
    try:
        return subprocess.run(command, cwd=ROOT, capture_output=True, text=True).stdout.strip()
    except OSError:
        return ""


def identity():
    """Names of whoever runs this. Not on build servers, whose names are ordinary words."""
    if os.environ.get("CI"):
        return []
    names = {"home directory": os.path.expanduser("~"), "user name": getpass.getuser(), "computer name": socket.gethostname().split(".")[0],
             "name in git": output("git", "config", "user.name"), "mail address in git": output("git", "config", "user.email")}
    if sys.platform == "darwin":
        names["full name"] = output("id", "-F")
    ordinary = {"root", "user", "admin", "runner", "ubuntu", "localhost", "debian"}
    return [(kind, re.compile(rb"(?i)(?<![A-Za-z0-9])" + re.escape(name.encode()) + rb"(?![A-Za-z0-9])"))
            for kind, name in names.items() if len(name) > 3 and name.lower() not in ordinary]


def files(arguments):
    if not arguments:
        listing = subprocess.run(["git", "ls-files", "-co", "--exclude-standard", "-z"], cwd=ROOT, capture_output=True, check=True).stdout
        yield from sorted({os.path.join(ROOT, x.decode()) for x in listing.split(b"\0") if x})
        return
    for argument in arguments:
        if not os.path.exists(argument):
            sys.exit(f"{argument} does not exist")
        if os.path.isfile(argument):
            yield argument
        for folder, _, names in os.walk(argument):
            yield from (os.path.join(folder, x) for x in sorted(names))


def mails(text, pattern):
    at = text.find(b"@")
    while at >= 0:
        for match in pattern.finditer(text, max(at - 64, 0), at + 128):
            yield match[0]
        at = text.find(b"@", at + 1)


def search(data, names):
    binary = b"\0" in data[:8192]
    # Without zero bytes, UTF-16 text is plain text.
    for text in (data, data.replace(b"\0", b"")) if binary else (data,):
        for match in HOME.finditer(text):
            if match[1].lower() not in ALLOWED_HOME:
                yield "home directory", match[0]
        for mail in mails(text, MAIL_IN_BINARY if binary else MAIL):
            if not ALLOWED_MAIL.match(mail):
                yield "mail address", mail
        for kind, pattern in names:
            if pattern.search(text):
                yield kind, None
    if not binary:
        for match in ACCOUNT.finditer(data):
            if match[1].lower() not in ALLOWED_ACCOUNTS:
                yield "GitHub account", match[0]


def main():
    names, count, found, seen = identity(), 0, 0, set()
    for path in files(sys.argv[1:]):
        if os.path.islink(path) or not os.path.isfile(path):
            continue
        status = os.stat(path)
        if (status.st_dev, status.st_ino) in seen:  # another link to the same file
            continue
        seen.add((status.st_dev, status.st_ino))
        count += 1
        name = os.path.relpath(path, ROOT)
        if any(pattern.search(name.encode()) for kind, pattern in names if kind != "home directory"):
            print(f"{name}: a name in the file name")
            found += 1
        with open(path, "rb") as file:
            for kind, text in sorted(set(search(file.read(), names)), key=str):
                print(f"{name}: {kind}" + (f" {text.decode(errors='replace')}" if text else ""))
                found += 1
    print(f"{count} files searched, {found} finds")
    return 1 if found or not count else 0


if __name__ == "__main__":
    sys.exit(main())
