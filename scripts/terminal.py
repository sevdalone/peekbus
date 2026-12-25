#!/usr/bin/env python3
import ctypes, json, os, pathlib, subprocess, sys, tempfile, time

windows = os.name == "nt"


def read_console():
    kernel = ctypes.windll.kernel32
    kernel.CreateFileW.restype = ctypes.c_void_p
    screen = ctypes.c_void_p(kernel.CreateFileW("CONOUT$", 0xC0000000, 3, None, 3, 0, None))
    text, count = ctypes.create_unicode_buffer(120 * 40), ctypes.c_ulong()
    kernel.ReadConsoleOutputCharacterW(screen, text, 120 * 40, ctypes.c_ulong(0), ctypes.byref(count))
    return text[:count.value]


if sys.argv[1] == "--in-console":
    code = subprocess.run(sys.argv[3:]).returncode
    pathlib.Path(sys.argv[2]).write_text(f"{code}\n{read_console()}", encoding="utf-8")
    sys.exit()

app = str(pathlib.Path(sys.argv[1]).absolute())
home = tempfile.mkdtemp()
pathlib.Path(home, "connections.json").write_text(json.dumps([{"Id": "0" * 32, "Name": "Shop test", "Kind": "RabbitMq", "Host": "http://localhost:1", "User": "made-up", "VirtualHost": "/"}]))
environment = {**os.environ, "PEEKBUS_HOME": home}
failures = 0


def check(name, passed, seen=""):
    global failures
    failures += not passed
    print(f"{'ok  ' if passed else 'FAIL'} {name}{'' if passed else f': {seen!r}'}", flush=True)


def ask(*words):
    try:
        done = subprocess.run([app, *words], env=environment, capture_output=True, timeout=20)
        return done.returncode, done.stdout.decode("utf-8", "replace"), done.stderr.decode("utf-8", "replace")
    except subprocess.TimeoutExpired:
        return "still running after 20 s", "", ""


def in_console(*words):
    answer = pathlib.Path(home, "console.txt")
    answer.unlink(missing_ok=True)
    subprocess.run([sys.executable, __file__, "--in-console", str(answer), app, *words], env=environment, creationflags=subprocess.CREATE_NEW_CONSOLE, timeout=60)
    return answer.read_text(encoding="utf-8")


seen = ask("--help")
check("help", seen[0] == 0 and "Open the saved connection shop-test" in seen[1], seen)
seen = ask("nowhere")
check("unknown name", seen[0] == 2 and "You have: Shop test." in seen[2], seen)
seen = ask("./no-such-folder")
check("unknown folder", seen[0] == 2 and "There is no folder" in seen[2], seen)
seen = ask("amqp://user:made-up@localhost")
check("address refused", seen[0] == 2 and "Don’t type a connection string" in seen[2] and "made-up" not in seen[2], seen)
if windows:
    seen = in_console("--help")
    check("help in a console window", seen.startswith("0\n") and "Open the saved connection shop-test" in seen, seen.strip())
    seen = in_console("Endpoint=made-up")
    check("apostrophe in a console window", seen.startswith("2\n") and ("Don’t type" in seen or "Don't type" in seen), seen.strip())

window = subprocess.Popen([app], env=environment)
try:
    time.sleep(10)
    check("window opens and stays open", window.poll() is None, window.poll())
    for name, words in {"bring forward": [], "open a connection": ["shop", "test"], "search this folder": ["."], "open it again": ["Shop test"]}.items():
        started = time.monotonic()
        seen = ask(*words)
        check(f"{name} in the open window, {time.monotonic() - started:.1f} s", seen[0] == 0, seen)
    check("window still open", window.poll() is None, window.poll())
finally:
    window.kill()
    window.wait()
if not windows:
    link = pathlib.Path(home, "peekbus")
    link.symlink_to(app)
    app = str(link)
    seen = ask("--measure-startup")
    check("start through a link", seen[0] == 0 and "startup-ms" in seen[1], seen)
sys.exit(failures > 0)
