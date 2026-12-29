---
title: "Share a document"
description: "Give people, groups or anyone with a link access to one document, publish it as a page, and take access away."
---

Everyone in a workspace can open its documents, unless one is restricted. **Share** in the editor's top bar changes who
else can.

- [Share a document](#share-a-document)
- [Stop sharing](#stop-sharing)
- [Sharing](#sharing)
- [Public pages](#public-pages)

## Share a document

1. Open the document and choose **Share**. In a Team, **Only people added here** keeps it to the people you add and the
   workspace's Owners and Admins.
2. Find a person or group and choose what they may do: **Can view**, **Can comment** or **Can suggest**. For an address
   that nobody in Arxtic has, choose **Invite by email**.
3. To let in anyone who signs in, turn on the link and choose its level and when it ends. For a named audience, leave it off.

**Before you publish to the web,** read the title, the text and the mentions as a stranger would. Names and other
private details in them are public then, and the names of sources too if you show them.
[What a public page shows](#public-pages) has the whole list.

## Stop sharing

Open **Share** and look at each way in, because ending one leaves the others:

1. **Public page:** an Owner or Admin chooses **Unpublish**. The address stops working at once, and publishing again
   makes a new one.
2. **The link:** choose **Turn off link**, or **Make a new link** to replace it. Both take back what people got through it.
3. **People, groups and invitations:** remove each one. Somebody may still come in through another group.
4. **The workspace:** its members can open the document unless you choose **Only people added here**.

## Sharing

Workspace membership gives access to every document of a workspace ([Roles and access](ARXTIC.md#roles-and-access)) that isn't
restricted. **Share** in the editor's top bar changes who else has access to one document:

- **Who it is for** (Teams). **Everyone in** the workspace, or **Only people added here**. A restricted document shows a
  lock. Only the people and groups added to it can open it, and always the workspace's Owners and Admins. Nobody else
  sees it: not in lists, search or Ask, not as a source document for other sections, and nothing about it is posted to a
  channel. Whoever restricts a document and whoever made it keep editing it. Its link and public page stay as they are,
  so turn those off too if they shouldn't open it. Its live sections stop feeding sections in other documents. A copy of
  it is restricted as well.
- **People.** Find someone by name in the workspace (Viewers, and on a restricted document also Members), or one person
  outside the workspace by their exact email address, which matches someone who has signed in to Arxtic with it and
  confirmed it. Their address isn't shown. Choose **Can view**, **Can comment** or
  **Can suggest**, or on a restricted document **Can edit** for a Member; change or remove it later. Viewers and people
  outside the workspace never edit: they suggest.
- **Invitations.** For an address nobody in Arxtic has, the same search offers **Invite by email**. The person gets an
  email that names you and the document, and opens it by signing in with that address, or making an account with it.
  Nobody else can use the invitation. If no email could be sent, you get the link to send yourself. Until it is accepted
  it is in the list with its address, for people who can edit the document; it ends after 30 days, or when one of them
  removes it, and then Arxtic no longer has the address.
- **Groups.** Share with a whole group the same way: a client's team, contractors, the board. In a group that can edit,
  Viewers and people outside the workspace can suggest.
  Owners and Admins make groups under **Groups** in the [settings](workspaces.md#settings) and choose who is in
  them, members and guests alike; Members see them there. Someone who joins a group gets every document it's shared
  with at once, and someone who leaves loses what the group gave them (their own shares stay). Changing or removing
  the group's share, or deleting the group, applies to everyone in it. The same search finds groups by name, and the
  list says how many people are in each.
- **The link** ("Signed-in people with the link") is off until someone turns it on, then **can view** with no expiry. It
  can be changed to **can comment** or **can suggest**, and set to expire in 1, 7 or 30 days or on a date (at most a
  year ahead). The dialog shows how many people opened it. **Make a new link** replaces it, and everyone who came
  through the old one loses what it gave; **Turn off link** takes that back too. An expired link opens nothing; turning
  the link on again makes a new one.
- **Who changes sharing.** People who can edit the document, outside the trash. Every member who can open it sees who
  has access; only people who can change it see the link's address. Owners and Admins also publish the document as
  a [public page](#public-pages).

**Opening a link** (`/l/<token>`): someone signed out signs in first and comes back. A member lands on the document in
their workspace; anyone else becomes a guest at the link's level. An invitation (`/invited/<document>`) opens the same
way, only for the address it was sent to.

**Guests** are signed-in people outside the workspace who hold a share (their own or a group's) or came through the
link. They find what was shared with them under **Shared with me** (`/shared`), where they can also leave a document. A
guest's editor (`/shared/d/<id>`) has the Changes and Comments tabs, exports and printing, and is read-only unless they
can suggest. Guests never see the workspace, its other documents, sources, live section settings or version history,
never trigger AI, take no seat, and see presence with a **G** badge. A workspace's plan may limit how many guests it has
(`guests`). A member who is removed but holds a share becomes a guest at once.

**Taking access away is immediate.** Removing or lowering a share or a group's share, someone leaving a group, a
group deleted, a guest leaving, a document restricted, and the link being lowered,
replaced, turned off or expiring close the affected people's open editors at once ("Access removed") and refuse the
tokens they held. A raised level applies the next time their editor connects: on a reload, or within 15 minutes.
While a document is in the trash, guests lose access, and nobody can share it or turn its link on (removing access
still works).

## Public pages

Owners and Admins can publish a document, read-only, on the open internet: **Publish to the web** in the Share
dialog, when the workspace's plan includes `public_pages`. The page's address (`/p/<token>`) is the only way to it;
anyone who has it can read the document without signing in.

- **What it shows:** the title, "Updated …" and, for a document someone verified, "Last verified …" (the date only),
  the accepted content with a small **Live** marker on each live section that says when its sources were last checked and
  when it was last updated, and "Published with Arxtic". Someone who comes back sees "Changed since your last visit" on
  the sections that did; only their browser remembers the visit. An [embedded section](live-sections.md#embedded-sections) shows only while its own document has a
  public page too. Optionally, a footer listing the sources its live sections read ("Show the sources its
  live sections read": names, the last time each was read, and the addresses of web pages, feeds and GitHub
  repositories only, never those of APIs, Google Drive, Notion, Confluence, Slack, Jira, Linear or email), and "Under review" on a
  live section while a change to it waits. Both are off by default.
- **What it never shows:** what pending suggestions say, comments, anyone's name or email, the workspace, project or document
  ID, live section instructions and settings, sources' settings or credentials, version history, presence, or any
  other file of the workspace. Mentions show as `@Name` text, and links into Arxtic as their text.
- **It keeps itself current.** An open page checks for changes every 30 seconds while it's visible
  (`Public:PollSeconds`) and replaces only what changed, keeping the reader's place. It follows the saved document:
  an accepted suggestion is saved at once and people's typing within 10 seconds, and the page shows either at its
  next check.
- **Search engines.** The page asks crawlers to leave it out of search results with an `X-Robots-Tag: noindex, nofollow`
  header and a `robots` meta tag. Anyone with the link can still read it. It sends no referrer and loads nothing from other sites.
- **Ending it.** Unpublishing ends it at once; publishing again makes a new address. The page also stops while the
  document is in the trash, when the workspace is deleted, or when the plan no longer includes `public_pages`, and
  anyone who opens it then sees that it isn't available.
- **Reporting one.** "Report this page" at the end of a page sends the moderators a copy of what it shows. You sign in
  first, and whoever published it isn't told who you are. While they hide a page, or everything of a person or Team, nobody can open
  it, also after publishing it again. The Share dialog then says so, with a link to the decision and to an appeal.
