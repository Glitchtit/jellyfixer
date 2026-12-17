"""Stand-ins for Sonarr, Radarr, Bazarr, Seerr and the Claude API, for trying the plugin in a throwaway Jellyfin.

usage: standins.py MEDIA_FOLDER   (listens on :18900; /sonarr, /radarr, /bazarr, /seerr, and /v1 for Claude)
The scripted Claude always asks for the releases, then grabs number 1.
"""
import datetime
import json
import pathlib
import shutil
import sys
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

MEDIA = pathlib.Path(sys.argv[1])
MOVIE = MEDIA / "Films/Test Movie (2020)"
state = {"file": (1, "Test Movie (2020) WEBDL-1080p.mkv"), "queue": 0, "log": [], "recycle": "", "issues": [], "history": [
    {"id": 70, "eventType": "downloadFolderImported", "downloadId": "OLD", "data": {"fileId": "1"}}, {"id": 69, "eventType": "grabbed", "downloadId": "OLD", "data": {}}]}


def release(title, rejections=(), **kw):
    return {"guid": title, "indexerId": 1, "title": title, "quality": {"quality": {"name": "WEBDL-1080p"}}, "size": 4_000_000_000, "age": 9,
            "languages": [{"name": "English"}], "protocol": "usenet", "customFormatScore": 5, "downloadAllowed": True,
            "mappedMovieId": 1, "rejections": list(rejections), **kw}


def movie():
    fid, name = state["file"]
    return {"id": 1, "tmdbId": 999002, "path": "/data/media/Films/Test Movie (2020)", "runtime": 3, "originalLanguage": {"name": "English"},
            "movieFile": {"id": fid, "path": f"/data/media/Films/Test Movie (2020)/{name}", "sceneName": "Test.Movie.2020.1080p-BAD"}}


def radarr(method, path, body):
    if path == "system/status":
        return {"version": "7.0"}
    if path == "config/mediamanagement":
        return {"recycleBin": state["recycle"]}
    if path.startswith("movie"):
        return movie() if path == "movie/1" else [movie()]
    if path.startswith("release") and method == "GET":
        return [release("Test.Movie.2020.1080p-GOOD", ["Existing file meets cutoff: WEBDL-1080p"]), release("Test.Movie.2020.1080p-BAD"),
                release("Test.Movie.2020.CAM-X", ["CAM is not wanted in profile"])]
    if path == "release":
        state["queue"] = 1
        state["history"].insert(0, {"id": 80, "eventType": "grabbed", "downloadId": "D1", "sourceTitle": body["guid"],
                                    "date": datetime.datetime.now(datetime.UTC).isoformat(), "data": {}})
        return {}
    if path.startswith("queue"):
        if not state["queue"]:
            return {"records": []}
        state["queue"] += 1
        done = state["queue"] > 2
        return {"records": [{"id": 5, "movieId": 1, "downloadId": "D1", "title": "Test.Movie.2020.1080p-GOOD", "status": "completed" if done else "downloading",
                             "trackedDownloadState": "importBlocked" if done else "downloading", "statusMessages": []}]}
    if path.startswith("manualimport"):
        return [{"path": "/downloads/x.mkv", "quality": {}, "languages": [], "movie": {"id": 1},
                 "rejections": [{"reason": "Not an upgrade for existing movie file", "type": "permanent"}]}]
    if path == "command":
        new = "Test Movie (2020) WEBDL-1080p v2.mkv"
        shutil.move(MOVIE / state["file"][1], MOVIE / new)
        state.update(file=(2, new), queue=0)
        state["history"].insert(0, {"id": 81, "eventType": "downloadFolderImported", "downloadId": "D1", "data": {"fileId": "2"}})
        return {}
    if path.startswith("history/movie"):
        return state["history"]
    return {}


def seerr(method, path, body):
    """Issues are set through /state. Comments and resolving change them like the real one does."""
    if method == "GET":
        return {"results": [i for i in state["issues"] if i["status"] == 1]}
    _, number, action = path.split("/")
    issue = next(i for i in state["issues"] if i["id"] == int(number))
    if action == "comment":
        issue["comments"].append({"id": 900, "message": body["message"]})
    else:
        issue["status"] = 2
    return issue


def claude(body):
    # The SDK sends only the new messages ("threads"), so a tool result means the releases were listed.
    asked = isinstance(body["messages"][-1]["content"], list)
    call = ("grab_release", {"number": 1, "reason": "Different group, same quality.", "audio_languages": ["en"], "subtitle_languages": []}) if asked else ("list_releases", {})
    return {"id": "msg_1", "type": "message", "role": "assistant", "model": body["model"], "stop_reason": "tool_use", "stop_sequence": None,
            "content": [{"type": "tool_use", "id": f"toolu_{len(body['messages'])}", "name": call[0], "input": call[1]}],
            "usage": {"input_tokens": 1, "output_tokens": 1}}


class Handler(BaseHTTPRequestHandler):
    def handle_any(self):
        raw = self.rfile.read(int(self.headers.get("Content-Length") or 0))
        if "chunked" in self.headers.get("Transfer-Encoding", ""):
            raw = b""
            while size := int(self.rfile.readline(), 16):
                raw += self.rfile.read(size)
                self.rfile.readline()
            self.rfile.readline()
        body = json.loads(raw) if raw else None
        app, _, rest = self.path.lstrip("/").partition("/")
        path = rest.removeprefix("api/v3/")
        if app != "state":
            state["log"].append([self.command, self.path, body])
        if app == "state":
            state.update(body or {})
            answer = state
        elif app == "v1":
            answer = claude(body) if rest.startswith("messages") else {"id": "m", "type": "model", "display_name": "Stand-in", "created_at": "2026-01-01T00:00:00Z"}
        elif app == "radarr":
            answer = radarr(self.command, path, body)
        elif app == "seerr":
            answer = seerr(self.command, rest.removeprefix("api/v1/"), body)
        elif app == "sonarr":
            answer = {"version": "4.0"} if path == "system/status" else {"recycleBin": state["recycle"]} if path.startswith("config") else []
        else:
            answer = {"data": {"bazarr_version": "1.6"} if "status" in path else []}
        data = json.dumps(answer).encode()
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    do_GET = do_POST = do_DELETE = do_PATCH = handle_any

    def log_message(self, *args):
        pass


ThreadingHTTPServer(("0.0.0.0", 18900), Handler).serve_forever()
