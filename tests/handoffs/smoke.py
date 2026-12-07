"""Two-shift acceptance test. Run on a disposable deployment with a fresh database."""
import argparse
from concurrent.futures import ThreadPoolExecutor
from http.cookiejar import CookieJar
import json
import os
import secrets
from urllib.error import HTTPError
from urllib.request import build_opener, HTTPCookieProcessor, Request


class Browser:
    def __init__(self, base):
        self.base = base + "/api/turnbook"
        self.opener = build_opener(HTTPCookieProcessor(CookieJar()))

    def call(self, path, method="GET", body=None, status=200, headers=None):
        data = json.dumps(body).encode() if body is not None else None
        req = Request(self.base + path, method=method, data=data, headers={
            "Content-Type": "application/json", "X-Turnbook-Request": "1", **(headers or {})})
        try:
            response = self.opener.open(req, timeout=140)
        except HTTPError as e:
            response = e
        with response:
            raw = response.read()
            assert response.status == status, f"{method} {path} expected {status}, received {response.status}"
            return json.loads(raw) if raw else None


def run(base, inference):
    alice, ben, outsider = [Browser(base) for _ in range(3)]
    suffix = secrets.token_hex(4)
    lead, incoming = "alex_" + suffix, "jules_" + suffix
    password = secrets.token_urlsafe(24)
    def signup(session, name):
        return session.call("/signup", "POST", {"handle": name, "password": password})
    alice.call("/me", status=401)
    credentials = signup(alice, lead)
    signup(ben, incoming)
    signup(outsider, "guest_" + suffix)
    board = "/boards/" + alice.call("/boards", "POST", {"value":"Customer support"})["id"]
    outsider.call("/admin/overview", status=401)
    alice.call("/admin"+board, status=401)
    admin = Browser(base)
    secret = os.getenv("TURNBOOK_ADMIN_PASSWORD")
    if secret:
        admin.call("/admin/login","POST",{"username":"admin","password":secrets.token_hex(32)},status=401)
        admin.call("/admin/login","POST",{"username":"admin","password":secret},status=204)
        summary = admin.call("/admin/overview")
        assert summary["users"] >= 3 and summary["teams"] >= 1 and summary["boardCount"] >= 1
        assert admin.call("/admin"+board)["owner"] == lead
        admin.call("/me",status=401)
    outsider.call(board, status=404)
    team = alice.call("/me")["teams"][0]["id"]
    roster = "/teams/"+team
    target = {"value":incoming}
    outsider.call("/boards","POST",{"value":"Expenses","teamName":"Finance"})
    outsider.call(roster+"/members",status=404)
    outsider.call(board+"/invitees",status=404)
    outsider.call(board+"/invitations","POST",target,status=404)
    alice.call(board+"/invitations","POST",target,status=400)
    alice.call(roster+"/invitations","POST",target,status=403,headers={"Origin":"https://invalid.example"})
    alice.call(roster+"/invitations","POST",target,status=403,headers={"X-Turnbook-Request":""})
    alice.call(roster+"/invitations","POST",target,status=204)
    invites = lambda: ben.call("/me")["invitations"]
    invite = "/invitations/"+invites()[0]["id"]
    outsider.call(invite+"/accept","POST",status=404)
    ben.call(invite+"/decline","POST")
    assert not invites() and not ben.call("/me")["teams"]
    alice.call(roster+"/invitations","POST",target,status=204)
    invite = "/invitations/"+invites()[0]["id"]
    ben.call(invite+"/accept","POST")
    assert ben.call("/me")["teams"][0]["id"] == team and not ben.call("/me")["boards"]
    ben.call(board,status=404)
    ben.call(roster+"/invitations","POST",{"value":"guest_"+suffix},status=404)
    assert set(ben.call(roster+"/members")) == {lead,incoming}
    choices = alice.call(board+"/invitees")["people"]
    assert [p["handle"] for p in choices if not p["onBoard"]] == [incoming]
    outsider.call("/join","POST",{"value":"retired-link"},status=410)
    alice.call(board+"/invitations","POST",{"value":"guest_"+suffix},status=400)
    for _ in range(2):
        alice.call(board+"/invitations","POST",target,status=204)
    assert len(invites()) == 1 and invites()[0]["board"] == "Customer support"
    invite = "/invitations/"+invites()[0]["id"]
    outsider.call(invite+"/accept","POST",status=404)
    ben.call(invite+"/accept","POST")
    ben.call(invite+"/accept","POST",status=404)
    assert not invites()
    ben.call(board+"/invitations","POST",{"value":"guest_"+suffix},status=400)
    ben.call("/boards","POST",{"value":"Other desk","teamId":team},status=404)
    assert len(ben.call("/me")["boards"]) == 1
    state = lambda: alice.call(board)
    rev = lambda: state()["revision"]
    def change(session, action, body, status=204, revision=None, method="POST"):
        return session.call(board + "/" + action, method, {"revision": rev() if revision is None else revision, **body}, status)
    item = {"title":"Investigate tracking delays","next":"Check the carrier response.","owner":incoming,"priority":"high","status":"blocked"}
    done = {**item,"title":"Publish help article","status":"done"}
    initial = rev()
    change(alice, "items", {"items":[item,done]})
    change(ben, "items", {"items":[done]}, status=409, revision=initial)
    change(ben, "items", {"items":[item,{**item,"owner":"absent-member"}]}, status=400)
    assert len(state()["state"]["items"]) == 2
    note = "Tracking delays need a carrier update. The help article is live."
    change(ben, "publish", {"to":lead,"note":note}, status=403)
    change(alice, "publish", {"to":incoming,"note":note})
    change(ben, "items", {"items":[done]}, status=409)
    change(alice, "accept", {}, status=403)
    change(ben, "recall", {}, status=403)
    published = state()["state"]["pending"]
    assert published["from"] == lead and published["items"][0]["owner"] == incoming
    same_revision = rev()
    def accept_once(_):
        try:
            change(ben, "accept", {}, revision=same_revision)
            return 204
        except AssertionError as e:
            if "received 409" not in str(e):
                raise
            return 409
    with ThreadPoolExecutor(max_workers=2) as pool:
        assert sorted(pool.map(accept_once, range(2))) == [204,409]
    received = state()
    assert received["state"]["lead"] == incoming and received["state"]["pending"] is None
    carried = received["state"]["items"]
    assert len(carried) == 1 and carried[0]["status"] == "blocked"
    receipt_path = board + "/history/" + published["id"]
    receipt = ben.call(receipt_path)
    assert receipt["by"] == incoming and receipt["packet"]["items"] == published["items"]
    outsider.call(receipt_path,status=404)
    if secret:
        assert admin.call("/admin"+receipt_path) == receipt
        admin.call("/admin/users/guest_"+suffix+"/sign-out","POST")
        outsider.call("/me",status=401)
        admin.call("/admin/logout","POST",status=204)
        admin.call("/admin/overview",status=401)
    change(ben, "items/"+carried[0]["id"], {"item":{**item,"next":"Carrier confirmed delivery."}}, method="PUT")
    assert alice.call(receipt_path) == receipt
    change(ben, "publish", {"to":lead,"note":"Carrier confirmed delivery."})
    change(ben, "recall", {})
    assert state()["history"][0]["outcome"] == "recalled"

    if inference:
        before = state()
        proposals = alice.call(board + "/draft", "POST", {"value":"Check the carrier reply at 15:00. The banner issue is resolved."})
        assert proposals and all(p["quote"] in "Check the carrier reply at 15:00. The banner issue is resolved." for p in proposals)
        if inference == "fixture":
            assert len(proposals) == 1 and proposals[0]["title"] == "Check carrier reply"
        assert state()["revision"] == before["revision"]
        print("Two-agent note drafting returned evidence-backed suggestions and left the queue pending human review.")

    recovery = credentials["recovery"]
    outsider.call("/recover","POST",{"handle":lead,"password":password,"recovery":"wrong"},status=401)
    recovered = Browser(base)
    new_password = secrets.token_urlsafe(24)
    result = recovered.call("/recover","POST",{"handle":lead,"password":new_password,"recovery":recovery})
    assert result["recovery"] != recovery
    alice.call("/me",status=401)
    recovered.call("/logout","POST",status=204)
    recovered.call("/me",status=401)
    recovered.call("/login","POST",{"handle":lead,"password":new_password})
    current = recovered.call(board)
    assert current["owner"] == lead
    ben.call(board+"/remove-member","POST",{"revision":current["revision"],"value":lead},status=403)
    recovered.call(board+"/remove-member","POST",{"revision":current["revision"],"value":incoming},status=204)
    ben.call(board,status=404)
    current = recovered.call(board)
    assert current["state"]["lead"] == lead and current["state"]["items"][0]["owner"] == ""
    assert recovered.call(receipt_path) == receipt
    assert len(ben.call("/me")["teams"]) == 1 and not ben.call("/me")["boards"]
    recovered.call(board+"/delete","POST",{"revision":current["revision"],"value":"wrong name"},status=409)
    recovered.call(board+"/delete","POST",{"revision":current["revision"],"value":"Customer support"},status=204)
    recovered.call(board,status=404)
    assert recovered.call("/me")["teams"][0]["id"] == team
    replacement = recovered.call("/boards","POST",{"value":"New queue","teamId":team})["id"]
    assert ben.call(roster+"/members") == sorted([lead,incoming])
    ben.call("/boards/"+replacement,status=404)
    print("Passed account recovery, invitations, isolated boards, stale edits, draft freeze, concurrent pickup, carryover and immutable receipts.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("base")
    parser.add_argument("--inference",choices=["live","fixture"])
    args=parser.parse_args()
    run(args.base.rstrip("/"),args.inference)
