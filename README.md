# Sim i

A development and test emulator for IBM i code. It runs RPG, CL, DDS and embedded SQL against PostgreSQL, serves 5250 sessions and IBM's host servers, takes copies of files from a real IBM i, and lets you edit and debug from a browser or VS Code. It is for developing and testing away from the real system; it does not replace one: compiled objects don't run on it, and what it doesn't support is listed in [docs/rpg-support.md](docs/rpg-support.md).

It speaks TN5250E over Telnet, and five of IBM's host servers: the port mapper, sign-on, remote command, Network Print and the file server. All but the port mapper can also listen for TLS. New here? Start with [docs/getting-started.md](docs/getting-started.md).

It was split out of [GreenGlow Connect](https://github.com/tamingit/greenglow), where it ran the server's and browser's tests and the public demo.

**Status:** it serves the clients it was written for. The next goal is enough fidelity that IBM i Access Client Solutions (ACS) can connect to it and behave as it does with a real IBM i.

## Quickstart

You need Docker with the compose plugin. Sim i runs in one container and PostgreSQL, where it keeps every library, in another. Your source stays in a folder on your machine.

**1. Lay out your source.** The folder you give Sim i holds a folder for each library, and each of those a folder for each source file (or the members straight in it):

```
/home/you/work/erp/source/
  DEMOLIB/
    QRPGLESRC/invoice.rpgle      member INVOICE of DEMOLIB/QRPGLESRC
    QDDSSRC/custlistd.dspf
    QSQLSRC/tables.sql
```

No source yet? Use `examples/source`, the [sim-i-example](https://github.com/tamingit/sim-i-example) repository as a submodule (`git submodule update --init`, or clone with `--recurse-submodules`), or run the examples as they are: `cd examples && docker compose up --build` starts everything with a developer `DEV` / `ChangeMe!` (see `examples/compose.yml` and `examples/.env`).

**2. Point Sim i at it.** Put a `.env` beside `compose.yaml` naming the folder, who owns it, and a developer for yourself (see `.env.example`):

```bash
SIM_I_SOURCE=/home/you/work/erp/source   # or ./examples/source; ./source when it's left out
SIM_I_UID=1000                           # id -u: code-server edits the folder as this user
SIM_I_GID=1000                           # id -g
SIM_I_DEVELOPER_USER=YOU
SIM_I_DEVELOPER_PASSWORD=change-me
GREENGLOW_BREAKGLASS_PASSWORD=change-me-too
# SIM_I_USER=PRTUSER                     # the test user, made only when this is set
# SIM_I_PASSWORD=change-me-three
```

Sim i's container runs as a non-root user, so the files must be readable by everyone (a normal checkout is). Make the folder before the first start if it doesn't exist yet, so that it's yours rather than Docker's.

**3. Start it.**

```bash
docker compose up --build
```

This builds the images, starts PostgreSQL 17, waits until it's ready, then starts Sim i, which makes a library for each library folder and saves, checks and creates each member. Members with errors are listed in the log and don't stop it. code-server, GreenGlow and the proxy in front of them start beside it (see [One web address](#one-address)).

**4. Use it.**

- **Launchpad:** <http://localhost:8080/>, signing on as your developer: Code, Terminal, the source editor, Profiles and Receive, each opening in a tab of its own.
- **code-server:** <http://localhost:8080/code/>, VS Code on your source folder, for the developer only.
- **5250:** any TN5250 client on `localhost` port 2323. With `examples/source`, enter `CALL DEMOCUST/CUSTMNT`.
- **VS Code:** the debug server is on port 4711 (the extension is in `vscode/sim-i`).

Build the source with `BLDLIB` at a 5250 command line (see [RPG](#rpg)); after you change a member on your machine, `BLDLIB` again makes only what changed. The database, the IFS and the TLS certificate are kept in named volumes; `docker compose down -v` throws them away and starts clean.

**Without compose**, the same with plain `docker`:

```bash
docker network create sim-i
docker run -d --name sim-i-db --network sim-i -v sim-i-db:/var/lib/postgresql/data \
  -e POSTGRES_USER=simi -e POSTGRES_PASSWORD=simi -e POSTGRES_DB=simi postgres:17
until docker exec sim-i-db pg_isready -U simi -d simi; do sleep 1; done

docker build -t sim-i .
docker run --rm --name sim-i --network sim-i \
  -e SIM_I_DATABASE="Host=sim-i-db;Database=simi;Username=simi;Password=simi" \
  -e SIM_I_SOURCE_DIR=/source -v /home/you/work/erp/source:/source:ro \
  -v sim-i-ifs:/ifs -v sim-i-certs:/certs \
  -p 127.0.0.1:2323:2323 -p 127.0.0.1:8080:8080 -p 127.0.0.1:4711:4711 \
  -p 127.0.0.1:449:449 -p 127.0.0.1:8473:8473 -p 127.0.0.1:8474:8474 -p 127.0.0.1:8475:8475 -p 127.0.0.1:8476:8476 \
  sim-i
```

[docs/getting-started.md](docs/getting-started.md) goes on from here: checking source without starting anything, copying data from a real IBM i, and debugging in VS Code. [Running it](#running-it) has every option, and [a compose file for deploying the published image](#deploying-the-published-image-with-compose) on a server.

## What it does

**5250 display (Telnet, port 2323)**

- **Negotiation:** TN5250E, one option at a time as an IBM i does it: NEW-ENVIRON, then the terminal type, then end of record and binary. It asks for a value only once the client has agreed to the option. A client that refuses NEW-ENVIRON still gets a session.
- **5250 QUERY:** after the Startup Response Record it sends a 5250 QUERY, as an IBM i does. A display whose reply declares the enhanced user interface (ACS does, and GreenGlow does when its connection's Enhanced interface setting is on) gets windows as CREATE WINDOW, selection fields as DEFINE SELECTION FIELD, and the field control words for `ENTFLDATR`, `FLDCSRPRG` and `CNTFLD` (see [Display files](docs/rpg-support.md#display-and-printer-files)). Any other display gets them drawn with characters.
- **Device names:** it honours the device name a client asks for (`DEVNAME`). Without one, it makes one up. A name already in use gets the Startup Response Record's error code, as on a real system.
- **Automatic sign-on:** as an IBM i does (RFC 4777), it sends a random seed in its NEW-ENVIRON request. A client that answers with a user (`USER`) and a password (`IBMSUBSPW`) skips the sign-on screen and goes to the profile's initial program or the main menu. The password can be plain text (an empty or all-zero `IBMRSEED`) or a substitute made with both seeds: DES at password levels 0 and 1, SHA-1 at 2 and 3, as for the host servers. If the user is unknown or disabled, or the password is wrong or has expired, the sign-on screen shows the reason. A client that sends `IBMSENDCONFREC=YES` also gets the RFC's code in the Startup Response Record (`0002` unknown user, `0003` disabled, `0004` wrong password, `0005` expired). Device errors such as a name in use come first. `IBMCURLIB`, `IBMIMENU`, `IBMPROGRAM` and Kerberos tickets are ignored. The log says whether the sign-on worked, and why not, but never shows the password.
- **Screens:**
  - **Sign-on:** checks the user and password against the [users](#users), with an IBM i's messages for an unknown user, a wrong password or a disabled profile. The password field is case-sensitive.
  - **Change Password:** the expired user goes on to this screen, which needs the current password and the new one twice. F3 or F12 goes back to sign-on.
  - **Main menu:**
    - `4`: a list of placeholder items, three pages long, paged with Page Up and Page Down.
    - `5`: [source members](#rpg): list, edit, check and compile them.
    - `132`: a 27 × 132 screen.
    - **Command line:** `CALL`, `CRTBNDRPG`, `CRTSQLRPGI`, `CRTDSPF`, `RUNSQLSTM`, `RUNSQL`, `DLTPGM`, `DLTF`, `WRKMBRPDM`, `STRSEU`, the [CL and build commands](#cl), and any command made with `CRTCMD`. Each runs in the session's job, which keeps its library list, overrides and service programs until sign-off. Any other command says it isn't found. The command line is two rows (153 characters), as an IBM i's. **F9** retrieves the commands run from it, the last first and further back at each press (the last 20, round again after the first); Enter runs the one shown. **F4** (or `?` before a command) prompts for its parameters: a field for each, filled in from what was typed, with the values it takes beside it; Enter runs the command made from them (leaving out what's still a default), F5 puts the defaults back and F12 returns to the command line. `BLDLIB`, `CALL`, the create commands, `RUNSQL`, `RUNSQLSTM`, the library, data area and user profile commands and `STRSEU` have prompts (`src/SimI/Prompts`, as CMD source), and so does any command made with `CRTCMD`, from its own definition (`PROMPT`, `CHOICE`, `DSPINPUT(*NO)`).
    - `90` or `signoff`: ends the session.
    - F3: back to the sign-on screen.
- **Logs:** it logs what clients do, but never the contents of a password field.

**Host servers**

Password levels 0 and 1 use DES; 2 and 3 use SHA-1. Sim i runs at level 2.

- **Port mapper (port 449):** tells a client which port a service is on, as JTOpen and ACS ask before connecting to a host server. It knows `as-signon`, `as-rmtcmd`, `as-netprt` and `as-file` when they run, and answers that there's no such service for anything else, including the TLS names (`as-signon-s`). It logs each name asked, so the log shows which services a client wants.
- **Sign-on (port 8476):**
  - **Sign-on:** checks the user and password, and answers with the sign-on dates and the server's CCSID (37). It claims to be IBM i 7.5.
  - **Change password:** checks the old password, and the new one: it can't be empty, too long, or the same as the old one.
  - **Not supported:** profile tokens, Kerberos and multi-factor authentication.
- **Remote command (port 8475):** runs CL commands and calls programs, as ACS does after signing on. The [RPG commands](#rpg) (`CALL` of a program made from source, `CRTBNDRPG`, `RUNSQL` and so on) really run, and a program made from source is called with its parameters as bytes laid out as on an IBM i. A failed one answers return code `0400` (command) or `0500` (program) with no messages; the log says why. Anything else runs nothing: every other command succeeds with no messages, and so does every other program call. A few programs get real answers:
  - `QSYCKUFU` (Check User Function Usage): every function is allowed for every user (the API's `2`; `1` means not allowed). ACS checks its functions this way, such as `QIBM_XE1_5250` for the 5250 emulator.
  - `QGYOLSPL`, `QGYGTLE` and `QGYCLST` (the open list of spooled files): ACS's Printer Output view lists spooled files this way, in format OSPL0300 or OSPL0400, and filters by user. It lists the placeholder files (owned by the main user) and what RPG programs printed (owned by the user who ran them).
  - `QWCRTVCA` (Retrieve Current Attributes): the server job's name.
  - `QSYRUSRI` (Retrieve User Information), formats `USRI0200` and `USRI0300`, for `*CURRENT` or any profile: its user class, special authorities, group profile and supplemental groups (the rest of the format is zeros). A profile that isn't there is `CPF2204` in the error code. GreenGlow Connect calls it at each IBM i sign-in to see whether the IBM i makes the profile an administrator.
  - **Any other program:** its output parameters come back filled with zeros. For an IBM API, zeros in the error code parameter mean success.

  The log names each command and program, with the program's parameter sizes and, for `QSYCKUFU`, the function checked. It never logs a command's parameters or other programs' data, which can hold passwords.
- **Network Print (port 8474):** it lists placeholder spooled files and sends their contents. After those come the spooled files RPG programs printed, as *SCS files (see [RPG](#rpg)).
- **File server (port 8473):** the [integrated file system](#ifs) by path, as JTOpen's `IFSFile` streams, ACS and GreenGlow's Files panel use it. It exchanges attributes (datastream level 24, path names in UTF-16) and then: lists a folder's entries (a pattern such as `folder/*`, with `*` and `?`, whatever their case; an empty folder is return code 2, as on an IBM i), each with a restart ID, and goes on after a restart ID or name; opens a file to read, write or both, with the IBM i's open options (create or open, create or replace, create but fail if there, open or fail, replace); reads, writes (in requests of up to 64 MiB) and closes; creates and deletes folders (only empty ones) and files; and renames, never over a name in use. A refusal has the IBM i's return code: 2 no such file, 3 no such folder, 4 a name already in use (or a folder opened as a file), 6 no such handle, 9 a folder that isn't empty, 13 a path that leads out of the IFS, a change in `/QSYS.LIB` (its libraries are in the database, not files) or a write through a handle opened for reading. The reading requests were checked against a real IBM i; the writing ones follow IBM's Toolbox for Java and are still to be checked against one. Text is kept as UTF-8, which Sim i's programs read: a file created or replaced with another text CCSID (37, 367, 819, 1252, 1200 or 13488) is converted to UTF-8 when it is closed, unless it doesn't look like text in that CCSID (a NUL byte, broken UTF-16) or is over 64 MB; UTF-8, binary (65535) and untagged files are kept as sent, and no tag is stored. The log names each request and path, never a file's contents.

<a id="rpg"></a>**RPG, SQL and source**

Sim i runs RPG IV, free-form and fixed-form, against PostgreSQL. It has libraries, and each library is a schema of the database `--database` (or `SIM_I_DATABASE`) names, a connection string such as `Host=127.0.0.1;Database=simi;Username=simi;Password=simi`: its source members, the programs and display files made from them, and the tables SQL works on. `QGPL` is always there; it's the current library, and its schema also holds the users and the spooled files, so it can't be deleted.

- **Libraries:** `WRKLIB` on the 5250 command line (or System Options, option 2) lists them with what each holds (source members, objects and tables): F6 makes one, 4 deletes one after asking. `CRTLIB LIB(NAME)` makes one and `DLTLIB LIB(NAME)` deletes it and its file (on the command line or through the remote command server), and so does `CREATE SCHEMA NAME` in an SQL script. A name is up to 10 letters, digits, `#`, `$`, `@` and `_`. There can be as many as you like.
- **Names:** a program, file or member named without a library is looked for in every library, `QGPL` first and then the rest by name (there's no library list to set). Name the library, as `CALL MYLIB/PROG`, to be sure. SQL does the same: `LIB.TABLE` and `LIB/TABLE` are that library's table, and a table with no library is looked for in each library, and made in `QGPL`. `QTEMP` is the database session's temporary schema, shared by every job and gone when Sim i stops.

- **Getting source in:**
  - **Folder:** `--source-dir` (or `SIM_I_SOURCE_DIR`) names the folder `BLDLIB` builds from: `.rpgle`, `.sqlrpgle`, `.rpgleinc`, `.dspf`, `.prtf`, `.sql`, `.clle` and `.cmd` files. Sim i doesn't read it at start-up: run `BLDLIB` (`LIB`, `SRCFILE`, `SRCMBR` narrow it; `OPTION(*ALL)` builds every member, not only what's new or changed; `INIT(*NEW | *YES | *NO)` runs a library's `initial.json`; `TABLES(*RECREATE)` drops a file's table and makes it again, empty, with what's over it, where `*KEEP` keeps it and warns). It lists what it did in spooled files `QPBLDOK`, `QPBLDWRN` and `QPBLDERR`. A library with ARCAD's metadata (a `.arcad` folder) is built as ARCAD builds it (`ARCAD(*NO)` turns that off): each member as the module or program ARCAD says, into the library its location (`*L01` ...) is, worked out from the source; then what ARCAD's generated CL makes, with `&O` and `&N` the object's library and name: data areas, data queues and binding directories (`.DTAARA`, `.DTAQ`, `.BNDDIR`), service programs (`.ILESRVPGM`), and programs bound from modules (`.ILEPGM`, and `NAME_TYPE.ile`, which binds member `NAME.TYPE`'s module with others). A program or service program bound from several modules finds their procedures first, and a binding directory's `*MODULE` entries count, as on an IBM i. Generated CL runs again when it changes or a module it binds was made again; a data area that's there is kept, as a table is. ARCAD's work library for generating objects (one whose members' objects all go to other libraries, such as `ARCGENTMP`) is left out unless it's named. Work management objects (job queues, subsystems) and the kinds of source Sim i doesn't build (SQL procedures, panel groups) are listed as warnings. Each folder directly in it is a library, made when it's missing, and a folder in that is the source file: `MYLIB/QRPGLESRC/prog.rpgle` is member `PROG` of `MYLIB/QRPGLESRC`. `#035` in a name, as ARCAD writes `#`, is read as `#`: `c#035inactive.rpgleinc` is member `C#INACTIVE`. A file directly in a library's folder goes in the source file its type usually has (`QRPGLESRC`, `QDDSSRC` or `QSQLSRC`), and a file directly in the source folder goes to `QGPL`. A member is named for its file. Members that are new or changed are saved, checked and created: copy members first, then SQL (scripts that create tables before scripts that fill them; a script that only drops isn't run), then display and printer files, then RPG programs (a `NOMAIN` module becomes a service program), then CL programs. Commands aren't created: `CRTCMD` names their program. A program keeps the copy members it was compiled with, as on an IBM i: a copy member that changed has `BLDLIB` compile every program that copies it again. Run again, nothing changes unless a file did. A library new to Sim i then runs the [`initial.json`](#initial) in its folder, once.
  - **5250:** option 5 on the main menu is System Options, and its option 3 (or `WRKMBRPDM`) lists members: 2 edits, 4 deletes, 5 shows the diagnostics, 14 compiles; F6 makes a new one. `STRSEU SRCFILE(QRPGLESRC) SRCMBR(NAME)` opens the editor directly. Source lines are 72 columns; line commands are `I` (insert after) and `D` (delete). F3 saves, F12 cancels.
- **Checking:** saving a member checks it as an IBM i's compiler would, and records by line what's wrong, what Sim i can't run, and what it translated or ignored. RPG is checked for syntax, then for names, types, calls and flow (an undefined name, a number given to a character field, a condition that isn't an indicator, the wrong number of parameters, `LEAVE` outside a loop and the like). An error makes nothing, as on an IBM i: `CRTBNDRPG` fails with `RNS9310`, `CRTSQLRPGI` with `SQL9001`, and a program calling a procedure no service program exports isn't bound (`CPF5D04`). A program is still created with lines it can't run; reaching one ends the program with a message naming the line. [docs/rpg-support.md](docs/rpg-support.md) lists what's checked and what isn't supported. `--source-dir DIR --check` does only the checking, prints the findings and exits with code 3 when something is in error or isn't supported.
- **Running:** `CALL PGM(NAME) PARM(...)` on the 5250 command line (the program's screens and `DSPLY` messages appear in the session) or through the remote command server. A program starts fresh on every call, as if it always ended with `*INLR` on.

*RPG supported:* free-form and fixed-form RPG, alone or mixed, with the RPG cycle (a primary file read record by record, control breaks, total-time calculations, O specs printing heading, detail, total and exception lines). Native record I/O on database files (`CHAIN`, `SETLL`, `READE` and the rest) over physical and logical files made from DDS with `CRTPF` and `CRTLF`, and over SQL tables, views and indexes. Data structures are bytes laid out as on an IBM i, so `OVERLAY`, `MOVE` and pointers (`BASED`, `%ADDR`, `%ALLOC`) work. `EXTPROC` prototypes call the integrated file system's C APIs (`open`, `read`, `write`, `stat`, `opendir` ...) on the IFS folder, and `system`, `sleep`, `getenv`. Data areas, `/COPY` of stream files, `SRCSTMF`, `SORTA`, `EVAL-CORR`, `*INZSR`, `*PSSR`, `ON-EXIT`, `SND-MSG`, `DIM(*AUTO)`, compile-time arrays and about 100 built-in functions. Also the PSDS, `infds`, `usropn` files, service programs through `bnddir`, and `QCMDEXC`. A mainline repeats until `*INLR` is on or a `RETURN`, as on an IBM i. What's checked, what runs and what isn't supported is in [docs/rpg-support.md](docs/rpg-support.md).

<a id="web"></a>*Web source editor:* with `--web-port 8080`, the page at http://localhost:8080/source lists every member with a dot for its state, and edits and uploads source. Sim i's site opens on a launchpad (`/`), where you sign on: a tile for each of its pages (the source editor, Profiles, Receive) and, when they're on the same site, code-server and the terminal, each opening in a tab of its own that a second click goes back to. Sign on with a user profile of Sim i: with a developer set, one in the administrators' group (see [One web address](#one-address)). Save & compile (Ctrl+S) checks and compiles the member and lists what was found by line: errors (what an IBM i's compiler rejects, or a compile that failed) in red, and what Sim i can't run (and SQL on tables that aren't there) as warnings. Uploading files, or a folder laid out as `--source-dir` reads one (`LIBRARY/FILE/member.ext`), saves and compiles each in the order they depend on each other, and lists each file as error, warning or OK. Changes need the page's own header, so a page on another site can't make them.

<a id="profile"></a>*Profiles (flame graphs):* with `--web-port`, the **Profiles** page (`/profile`) shows where each of the last 30 program calls spent its time. Every top-level `CALL` (from a 5250 session, the remote command server or a debugger) is recorded: the programs it called, RPG procedures (a service program's with its name), subroutines and source lines, CL commands, and a bar for each SQL statement (its text as translated, with parameter markers, never values), database file operation (`CHAIN CUSTPF`), printer file and display operation (`EXFMT CUSTSCR`, which is time waiting for the user). Time is elapsed time, so waiting on PostgreSQL, the user or a breakpoint shows where it happened. Pick a run to see its flame graph: width is time, colour the kind of bar; hover for its time, its share of the run and how often it was entered, click to zoom in, and untick Source lines to merge each procedure's lines. Below it, the 20 things with the most time of their own. Download folded stacks gives the format [speedscope](https://www.speedscope.app) and `flamegraph.pl` read. Profiles are kept in memory only, and recording one makes a program run somewhat slower.

<a id="debug"></a>*Debugging RPG and CL from VS Code:* with `--debug-port 4711` Sim i is a debug server (it speaks the Debug Adapter Protocol), and the extension in [`vscode/sim-i`](vscode/sim-i) makes VS Code its debugger, working on the source files of your repository (a folder laid out `LIBRARY/FILE/member.ext`, as `--source-dir` reads one):

- **A program's files:** "Sim i: Files of This Program" (the database icon above an RPG source file) lists the files the program uses: its file declarations, the tables its embedded SQL names and the files its data structures are described by (`EXTNAME`), each with what it is on Sim i and how many records it has there. "Find them on the IBM i" looks for them in the libraries of a real IBM i (`simI.remoteHost`, `remoteUser`, `remoteLibraries`), with each one's records, size and estimated size here, and adds the physical files that the program's logical files are over. The ones not here yet are ticked; each can have a filter ("only records where"), and Copy brings them across, as `SAVRSTOBJ` does, and compiles the program again.
- **Saving compiles:** each source file saved in VS Code is sent to Sim i (through `--web-port`), which saves the member, checks it and compiles it; what it finds is listed under Problems, by line, errors and warnings as the web editor has them. Commands send one file or a whole folder.
- **Launch** calls a program (the one whose source is open, or `"program": "MYLIB/MYPGM"` with `"parms"`). One with a display file runs in your 5250 session that waits at a command line (on the main menu), as though you had typed the `CALL` there: its screens show in that session (GreenGlow at `/terminal/`, or any 5250 client), and it stops at your breakpoints. With no such session, VS Code opens the terminal (`simI.siteUrl`) and the program starts once you sign on. Any other program runs in a job of its own, `DSPLY` going to the debug console; `"terminal": true` or `false` in the launch configuration says which instead. **Attach** debugs a user's jobs, whatever they run: call the program in that user's 5250 session, and the session stops at a breakpoint, its screen waiting, until you continue.
- **Breakpoints** on lines, with a condition (an RPG expression: `custno = 1042 and %trim(name) <> ''`), a hit count, or a message to log instead of stopping. **Data breakpoints** ("Break on Value Change" on a variable) stop the program after the statement that changes the value, as IBM i's `WATCH` does. With "Errors that end the program" on, a program stops where an RPG error is about to end it, with its variables still there.
- **Step** into, over and out of procedures and called programs; the call stack shows each program and procedure with its line.
- **Variables:** a procedure's parameters and locals, the program's globals and file fields, and the indicators; data structures open into subfields and arrays into elements, and a value can be changed. The watch list, hovering over a name, and the debug console take any RPG expression (`total + arr(i)`, `%subst(name:1:3)`, `cust.no`); in the console `eval name = value` changes a variable, as on an IBM i.
- **CL:** a CL program (`.clle` or `.clp`) is debugged as RPG is: breakpoints (with a CL condition, `&I *EQ 2`), stepping, its `&variables`, and CL in the watch list and the console (`&TOTAL + 10`, `%SST(&NAME 1 3)`, `eval &NAME = 'X'`; hovering over a name without its `&` finds it too). A subroutine `CALLSUBR` runs is a frame of its own, so stepping over and out of one works, and stepping into a `CALL` goes into the program, RPG or CL. An escape message no `MONMSG` takes stops the program on its line, as an RPG error does. A CL program runs in the 5250 session when it declares a display file (`DCLF`) or calls a program that has one, as a menu's CL does.

A debugger signs on with a user profile (the extension asks for the password once and keeps it in VS Code's secret storage); the debug port itself isn't encrypted. A program runs the source it was last compiled from, so a breakpoint in a file that's been changed and not saved is off by the lines added. Statements brought in by `/COPY` have their own line numbers, so a breakpoint on a line can stop in a copied statement of the same number. Code-server, or any editor with a Debug Adapter Protocol client, connects the same way.

<a id="ifs"></a>*Integrated file system:* the IFS's root is a folder on the host, `--ifs-dir` (default: `ifs` in the database folder, or a temporary one). Names are found whatever their case, as in the IFS's root file system, and no path leads out of the folder, through `..` or a symbolic link. A user's home directory, `/home/USER`, is made the first time they sign on, through any server (one that's there already, in any case, is kept). `/QSYS.LIB/LIB.LIB/FILE.FILE/MBR.MBR` paths are members. It's used by `/COPY` of stream files, `SRCSTMF` on `CRTBNDRPG`, `CRTSQLRPGI`, `CRTRPGMOD`, `CRTBNDCL` and `RUNSQLSTM`, the IFS commands (`MKDIR`, `RMDIR`, `RMVLNK`/`DEL`, `CHGCURDIR`/`CD`, `CPY`, `CPYTOSTMF`, `CPYFRMSTMF`) and RPG's IFS APIs.

<a id="savrst"></a>*Receiving a library from a real IBM i:* `SAVRSTLIB LIB(MYLIB) RMTLOCNAME(real.example.com)` fetches a library from a real system, and `SAVRSTOBJ OBJ(CUSTPF ORD*) LIB(MYLIB) RMTLOCNAME(real.example.com)` some of its objects (names, generic names or `*ALL`; `OBJTYPE(*FILE *DTAARA *MSGF)` and `OMITOBJ(ABC* XYZ)` narrow them; `RSTLIB(OTHER)` puts them in another library). On an IBM i these commands send a library *to* the remote system over ObjectConnect; here they bring it *from* it, over its FTP server (remote commands and binary transfers), as Sim i can't read a save. What comes across is the data and what describes it:

- **Physical files and SQL tables:** their fields, record format, key and records. A file made from DDS becomes a file made from DDS here (generated from its description, kept as the object's source), an SQL table an SQL table, with its long names and identity column. Packed, zoned and binary numbers, EBCDIC by each field's CCSID, dates in the field's format, varying-length fields and null values arrive as they are; deleted records leave their relative record numbers free. A file with several members comes with its first (the one named as the file, when there is one). LOB, DATALINK and ROWID columns are left out. `DATA(*NO)` receives the files without their records, and `WHERE('ORDDAT >= 20260101')` only the records that meet an SQL condition, written as the remote system takes it (the file is `A`, so `WHERE('RRN(A) <= 1000')` is each file's first thousand records).
- **Logical files, SQL indexes and views:** made again over the files received: a logical file from its key, fields and select/omit rules (or, when it has renamed or derived fields, from its DDS source member when the remote object still names one), an index from its key, a view from its definition in the catalog. One whose physical file or tables aren't here isn't made, and is listed.
- **Source physical files:** every member with its source type, checked as any saved member is.
- **Data areas and message files:** their values and message descriptions.
- **Not received:** programs, service programs, display and printer files and every other compiled object: compile them here from their source. Each is counted in the listing.

With the web source editor on (`--web-port`), its **Receive from an IBM i** page (`/receive`) does the same from a browser. Connect and list shows every object of the remote library with its records, its size there and an estimate of the room it takes here, beside the database's size and the room free on its server; choosing objects adds up what they need and says whether it fits before anything is received. Receive then runs in the background, one at a time, showing objects and records done, how much the database grew against the estimate, and each object as it finishes; it can be ended, which leaves the file it was on empty. The estimate is each file's size on the IBM i, less its deleted records, plus a fifth (PostgreSQL's rows, the relative record number and the key's index), and has been within a fifth for files of any size; logical files and views take no room, an index is taken to be as big as it is there. The free room is what `df` says on the database server, which PostgreSQL only runs for a superuser (compose's user is one); otherwise the page says it's unknown.

The command's message says how many objects and records came, and the spooled file `QPSRODSP` lists each object with what happened to it; an object that fails doesn't stop the rest (the command then ends with CPF3773). An object that's already here is replaced. The remote user is `RMTUSER(NAME) RMTPWD('password')` on the command, or better `SIM_I_REMOTE_USER` and `SIM_I_REMOTE_PASSWORD` in the settings, which keeps the password off the command line; that user needs to read the objects, and `DSPFD`, `DSPFFD`, `DSPOBJD` and `RUNSQL`. Sim i works in that session's QTEMP only and changes nothing else on the remote system. The session is encrypted when the remote FTP server offers TLS (`SECCNN(*SSL)` insists on it, `*NONE` doesn't try; the server's certificate isn't checked); when it doesn't, the password and the data cross the network in the clear, as with any FTP. `PORT(21)` names another port. A listing that one damaged file stops is asked again by first letter and then file by file, so one bad file costs time, not the library.

*SQL:* `exec sql` runs on PostgreSQL. Db2 for i syntax is translated where it differs: library qualifiers (`LIB/TABLE` and `LIB.TABLE`) become the library's schema, and QTEMP the session's temporary one; `CONCAT`, `CURRENT DATE` and the other special registers (local time, as Db2's), `WITH UR` and the other isolation clauses, `FOR READ ONLY`, `RRN()` (each table has a hidden `qsim_rrn` column for it), host variables and indicators, `GET DIAGNOSTICS ... ROW_COUNT`, `CREATE OR REPLACE TABLE`, identity columns (`IDENTITY_VAL_LOCAL()` from the table's own), row change timestamps (`GENERATED ALWAYS FOR EACH ROW ON UPDATE AS ROW CHANGE TIMESTAMP`, kept by a trigger to the microsecond), `WITH DEFAULT`, date arithmetic with labeled durations (`CURRENT DATE - 30 DAYS`, `DUEDATE + (n) MONTHS`, microseconds too), function-style casts (`INT(x)`, `DEC(x, 7, 2)`, `CHAR(x)`), `VALUE`, `VALUES 1, 2, 3` as three rows, `SET SCHEMA` in a script, and `QSYS2.USER_INFO_BASIC`, `SYSTABLES` and `SYSCOLUMNS`. `FETCH FIRST`, `OFFSET`, `MERGE` and the rest of standard SQL PostgreSQL runs as they are. A quoted name in capitals is the same as unquoted, as in Db2. Character comparisons with a literal ignore its trailing blanks, as Db2's do. Db2 scalar functions PostgreSQL lacks (`UCASE`, `DIGITS`, `YEAR`, `DAYS`, `POSSTR` and so on) are in the schema `qsim`. `SQLCODE` and `SQLSTATE` are set from PostgreSQL's SQLSTATE as Db2 sets them for the common cases. Cursors fetch forward only, and read their rows when they're opened. *Not supported, and reported when saving:* the rest of the system catalog and services (`QSYS2.`), `CALL`, `WHERE CURRENT OF`, multiple-row `FETCH`, and stored procedures and functions. There is no commitment control yet: each statement commits, and `COMMIT` and `SET OPTION` are ignored with a note.

*Display files (DDS):* record formats with named fields and constants, input and output fields, option indicators, `CAnn` and `CFnn` keys with response indicators, `DSPATR`, `COLOR`, `ERRMSG`, `EDTCDE`, `DATE(*YY)`, `OVERLAY`, and subfiles (`SFL`, `SFLCTL`, `SFLDSP`, `SFLDSPCTL`, `SFLCLR`, `SFLEND`, `SFLPAG`), including records of more than one line, which page by themselves. `EXFMT`, `WRITE`, `READ`, `READC`, `CHAIN` and `UPDATE` work on them. `DSPSIZ(27 132 *DS4)` files show 27 × 132 on a display that can (a 3477 or 3180 terminal type); opening one on a 24 × 80 display fails, as on an IBM i. Selection fields (`SNGCHCFLD`, `MLTCHCFLD` and `PSHBTNFLD`, with `CHOICE`, `PSHBTNCHC` and `CHCCTL`), continued fields (`CNTFLD`), `ENTFLDATR` and `FLDCSRPRG` use the enhanced 5250 interface on a display that has it. Windows (`WINDOW`, `WDWBORDER`, `WDWTITLE`) go over what's on the screen: the file's own records, or, for a file with an `ASSUME` record, what the job last showed. `RTNCSRLOC` returns the record and field the cursor was on; `ALARM` beeps; `PUTOVR` rewrites the record without clearing the screen; an `INVITE` record written and then `READ` by file name waits as long as `CRTDSPF ... WAITRCD(n)` says, then ends with status 1331, so a screen can refresh itself. Help isn't supported. Data with display attributes in it (`x'20'` to `x'3F'`) colors parts of a field, as on a real display.

*Printing:* `dcl-f name printer(width);` and `write name line;` collect lines, and when the program ends they become one spooled file named for the printer file, which the Network Print server lists and serves. A printer file made from DDS with `CRTPRTF` (`PAGESIZE`, `OVRFLW`) is externally described: `dcl-f name printer;` with no length, and `write RECORD;` prints the record's fields at their positions, with `SPACEB`, `SPACEA`, `SKIPB`, `SKIPA`, `PAGNBR`, `DATE`, `TIME` and `EDTCDE`, sets the `oflind` indicator at the overflow line, and starts new pages. `close` (or the program's end) makes the spooled file, named as `OVRPRTF ... SPLFNAME` says.

<a id="cl"></a>*CL:* `CRTBNDCL` makes a program from CLLE source, which runs `PGM`, `DCL` (`*CHAR`, `*DEC`, `*INT`, `*LGL`), `CHGVAR`, `IF`/`ELSE`, `DO`, `DOWHILE`, `DOUNTIL`, `DOFOR`, `SELECT`/`WHEN`/`OTHERWISE`, `LEAVE`, `ITERATE`, `SUBR`/`CALLSUBR`, `MONMSG` (on a command or the program, `CPF0000`-style generic ids), `CALL` with variables by reference, `SNDPGMMSG` (`*ESCAPE` ends the program; `*COMP` shows on the command line; `*STATUS` on the message line) and `RETURN`; expressions with `*EQ` and the like, `*AND`, `*OR`, `*NOT`, `*CAT`, `*BCAT`, `*TCAT`, arithmetic and `%SST`. Any other command runs as if typed, with `&VARIABLES` put in. `CRTCMD CMD(..) PGM(..)` makes a command from CMD source (`PARM` with `TYPE`, `LEN`, `DFT`, `RSTD`, `VALUES`), checked and run as typed: `LIB/CMD value`. The build commands: `CRTSQLRPGI ... OBJTYPE(*MODULE)`, `CRTRPGMOD`, `CRTSRVPGM`, `CRTPGM`, `CRTBNDDIR`, `ADDBNDDIRE`, `CRTPRTF`; and `ADDLIBLE`, `RMVLIBLE`, `OVRPRTF`, `DLTOVR`, `CHKOBJ`. `SNDSMTPEMM` sends nothing: it answers success for an address with an `@`. The user profile commands work on the [users](#users): `CRTUSRPRF` (`PASSWORD` a value, `*USRPRF`, the default, for the profile's name, or `*NONE`; `STATUS`, `PWDEXP`, `TEXT`, `CURLIB` for the default library, `INLPGM` and `INLMNU` (see [Users](#users)), `GRPPRF`, `SUPGRPPRF` and `SPCAUT`), `CHGUSRPRF` (the same; what it doesn't name is kept), `DLTUSRPRF`, and `DSPUSRPRF`, which answers with a line about the profile (`TYPE(*GRPMBR)`: its members), never its password. `GRTOBJAUT` and the like do nothing. `RUNSQLSTM ... ERRLVL(30)` or above doesn't fail for statements on tables that aren't there.

The examples are in `examples/source` (the [sim-i-example](https://github.com/tamingit/sim-i-example) repository, a submodule here: `git submodule update --init`), a library to a folder: `DEMOLIB` (a hello program, a customer list, and `ENHDEMO`, the enhanced 5250 interface's windows, selection fields and push buttons), `DEMOCUST` (a customer maintenance program with a 50-customer table, a list with search, lookup, create and print) and `CRMDEMO` (a CRM of 12 SQLRPGLE programs, a service program, windows, 27 × 132 screens, a dashboard that refreshes itself, printed reports, a CL build and a command; see below). `examples/compose.yml` runs them with everything in `compose.yaml` and the settings in `examples/.env`.

```bash
dotnet run --project src/SimI -- --source-dir examples/source --print-port 8474
# then sign on at port 2323 and enter: CALL DEMOCUST/CUSTMNT
```

The CRM (library `CRMDEMO`, described in its README) is built by its own CL program, as on an IBM i. Its `initial.json` runs it, `CALL CRMDEMO/CRMBUILD PARM('*YES')`, the first time `BLDLIB` builds the library, and makes its three users, `CRMUSR1`, `CRMUSR2` and `CRMUSR3` (password `Crm12345`), whose sign-on goes straight to the CRM's menu and signs off when they leave it:

```bash
dotnet run --project src/SimI -- --source-dir examples/source --print-port 8474
# sign on as CRMUSR1 for the CRM's menu; another user can run CRMDEMO/CRM, or CRMDEMO/CRM *DASH for the dashboard (27 x 132)
# CALL CRMDEMO/CRMBUILD PARM('*YES') puts the sample data back
```

<a id="initial"></a>**Initializing a library (`initial.json`)**

A library's folder can hold `initial.json`, which `BLDLIB` runs once, the first time it builds the library, after its members are built: users, then CL commands, then CSV files into tables. For example:

```json
{
  "users": [
    { "name": "CRMUSR1", "password": "Crm12345", "text": "CRM demo: Jordan Lee", "currentLibrary": "CRMDEMO",
      "initialProgram": "CRMDEMO/CRMMENU", "initialMenu": "*SIGNOFF" }
  ],
  "commands": [ "CALL CRMDEMO/CRMBUILD PARM('*YES')" ],
  "data": [ { "file": "data/regions.csv", "table": "REGION", "header": true } ]
}
```

- **`users`:** each is made with `CRTUSRPRF`, or changed with `CHGUSRPRF` when it's there. The keys are `name`, `password` (the profile's name when it's left out, as `*USRPRF` does), `text`, `currentLibrary`, `initialProgram`, `initialMenu`, `groupProfile`, `supplementalGroups`, `specialAuthorities` (a string, or a list of them), `status` and `passwordExpired`. The log names each user, never the password.
- **`commands`:** each runs as typed on a command line, as the user who runs `BLDLIB`, or as `"user": "NAME"` at the top of the file says.
- **`data`:** a CSV file in the library's folder into a table, as `CPYFRMIMPF` copies one: fields in the table's order, `"` around a field that holds a comma. The table is in this library unless qualified (`LIB/TABLE`). `"header": true` skips the first line; `"replace"` (true unless set to false) clears the table first, as `MBROPT(*REPLACE)` does.
- **Once:** a library that finished is marked as initialized (`QSIM_LIBRARY.INITIALIZED`) and isn't run again, even if the file changes. When a step fails, the log says which and why, the rest isn't run, and it's all tried again at the next `BLDLIB`, so a library's own commands should be safe to run twice. Libraries Sim i had before it kept track count as initialized. To run it again, `BLDLIB LIB(name) INIT(*YES)`; `INIT(*NO)` doesn't run it.
- **Its own library:** a folder with `initial.json` is a library even with no source in it, so a folder of users and data alone works.

<a id="users"></a>**Users**

Every server checks sign-ons against the same users: the 5250 sign-on screen, the sign-on server, Network Print and the remote command server. They're kept in the database, in the table `QGPL.QSIM_USER` (`USERNAME`, `PASSWORD`, `STATUS` `*ENABLED` or `*DISABLED`, `PWDEXP` `*YES` or `*NO`, `TEXT`, `DFTLIB`, `GRPPRF`, `SUPGRPPRF`, `SPCAUT`, `INLPGM`, `INLMNU`), so there can be as many as you like. A password changed through any server holds for all of them. These are made at start-up: `EXPUSER` and `LOCKUSER` always, and the test user `PRTUSER` only when `.env` sets `SIM_I_USER`, so that no profile with this well-known password exists unasked (one an earlier start made stays until `DLTUSRPRF PRTUSER`). Sim i says at start-up when no user can sign on.

| User | Password | Signing on with the right password |
|---|---|---|
| `PRTUSER` | `Secret12` | Signs on. |
| `EXPUSER` | `Expired1` | The password has expired. The 5250 screen goes on to Change Password; the sign-on server answers `0003000D` until the password is changed through it. |
| `LOCKUSER` | `Locked12` | The profile is disabled, so it can't sign on with any password. The 5250 screen says "User profile LOCKUSER cannot sign on."; the host servers answer `00020002`. |

- **Adding more:** option 5 on the main menu is **System Options**: 1 works with users, 2 with libraries, 3 with source members. Users runs Sim i's own user maintenance program, `USRMNT` (also `WRKUSRPRF`, or `CALL USRMNT`), which is RPG with a display file like any other and is put in `QGPL` at start-up unless it's there (so a copy you change is kept; delete it to get the original back). F6 creates a user, 2 changes one (a blank password keeps the old one), 4 deletes one and 5 lists a group profile's members. A change holds at the next sign-on. A copy still exactly as an earlier Sim i shipped it is replaced at start-up with the current one. Any SQL on `QSIM_USER` does the same. Passwords are kept as typed, so every server can check them: use placeholders.
- **Group profiles:** as on an IBM i, a group profile is a user profile that others name as their group profile (`GRPPRF`) or one of up to 15 supplemental groups (`SUPGRPPRF`). Give it the password `*NONE` so that nobody signs on as it (the 5250 screen says the password isn't correct; the host servers answer `00030010`). The rules are an IBM i's: a group profile has no group profile of its own, supplemental groups need a group profile, and a group profile with members isn't deleted until they leave it. A profile also has special authorities (`SPCAUT`: `*ALLOBJ`, `*SECADM`, `*JOBCTL`, `*SPLCTL`, `*SAVSYS`, `*SERVICE`, `*AUDIT`, `*IOSYSCFG`). Sim i checks no authority with them; they're there for clients that ask, through `QSYRUSRI`. Make and change them with `USRMNT` or the [user profile commands](#cl).
- **Default library:** each user has one (`DFTLIB`, `QGPL` to begin with, and it has to be a library that exists, as `QSIM_LIBRARY` lists them; if it's deleted, `QGPL` is used). It's where a program, display file or source member named without a library is looked for first, where the user's new source goes (the library on the new-member screen, and `STRSEU`), and where an SQL `CREATE TABLE` with no library makes its table. A table name with no library in other SQL still goes through the libraries in order, `QGPL` first.
- **Initial program and menu:** as on an IBM i, a profile's initial program (`INLPGM(LIB/PGM)`, `*NONE` to begin with) is called when it signs on at a 5250 screen, before any menu, and its initial menu (`INLMNU`) is what follows: `MAIN`, the main menu, or `*SIGNOFF`, which signs off when the program ends, so the user never reaches a command line. An initial program that fails goes back to the sign-on screen with its message. With no initial program, `INLMNU(*SIGNOFF)` signs off straight away, as on an IBM i. The program is called with no parameters: for a command that needs some, write a CL program that runs it. Set them with `CRTUSRPRF` and `CHGUSRPRF`, or a library's [`initial.json`](#initial). The host servers (the remote command server, ACS) don't run it.
- **The users above:** their names and passwords come from `.env` and are put in the table at each start, as written there, so a change to one of them in the table lasts until the next start. Every other user is left alone.
- **Setting them:** copy `.env.example` to `.env` and change the names and passwords. Sim i reads `.env` from the directory it starts in, or the file `--env-file` names. Variables set in the environment win over the file. For Docker, pass the file with `--env-file .env`, or leave that out to use the defaults.
- **Values:** write them without quotes, as Docker keeps quotes as part of the value. A user name is up to 10 characters. A password can be up to 27 characters on the 5250 sign-on screen, and up to 128 for the host servers.
- **Logs:** Sim i logs who signed on and why a sign-on was refused, but never a password.

**TLS**

As on an IBM i, TLS is a second port for the same server: Telnet on 992, sign-on on 9476, remote command on 9475, Network Print on 9474. A TLS session shares everything with a session on the plain port: device names, and the users. The port mapper stays unencrypted on 449, and tells clients the TLS ports when they ask for `as-signon-s`, `as-rmtcmd-s` or `as-netprt-s`.

- **Certificate:** `--tls-cert` names a PKCS #12 file without a password. If the file doesn't exist, Sim i makes a self-signed certificate there, good for 397 days, and writes its public part beside it as PEM (the same name, ending `.crt`) for clients to trust. Without `--tls-cert`, it makes a certificate that lasts only until it stops.
- **Names:** a certificate Sim i makes is for `localhost`, `127.0.0.1`, `::1`, the machine's name and the `--bind` address. `--tls-name` adds more, such as the name or address clients connect to.
- **Not supported:** client certificates.
- **Logs:** each TLS connection logs its TLS version, or why the handshake failed. A client that doesn't trust the certificate shows up as `certificate unknown`.

## Running it

`docker compose up --build` runs Sim i with every server, the web editor on port 8080, and the PostgreSQL it keeps everything in (see `compose.yaml`, and the [Quickstart](#quickstart) for loading your source).

<a id="one-address"></a>**One web address.** `compose.yaml` puts a proxy (Caddy) in front of three apps, so they share one address (port 8080, or `SIM_I_WEB_PUBLISHED_PORT`):

- **`/`: Sim i's web interface.** With a developer in `.env` (`SIM_I_DEVELOPER_USER` and `SIM_I_DEVELOPER_PASSWORD`), Sim i puts it in the administrators' group at each start: a group profile (`SIMADMIN`, or `SIM_I_ADMIN_GROUP`) with `PASSWORD(*NONE)` and every special authority, made if it isn't there. Then only that group's members use the web interface (add one with `CHGUSRPRF USRPRF(ANA) GRPPRF(SIMADMIN)`, or as a supplemental group). Anyone else who signs on is sent to the terminal, and a member taken out of the group loses their session at their next request. Without a developer, everyone uses it, as before.
- **`/code/`: code-server**, VS Code in the browser on the source folder, with Sim i's extension set up for the developer: saving compiles on Sim i, F5 debugs. When the folder has no `.vscode/launch.json`, one is written at its start, with two configurations: attaching to the developer's 5250 session, first, for programs with screens, and calling the program of the open RPG file. One that's there is never replaced. Only the developer gets in. The proxy asks Sim i (`/api/gate/code`) before each request, from the sign-on cookie of Sim i's page, and anyone not signed on is sent there first and back again. It has no password of its own, so nothing else may reach it. git works on the folder when it's a repository: commits carry `SIM_I_GIT_NAME` and `SIM_I_GIT_EMAIL`, and SSH remotes use the private key `SIM_I_GIT_SSH_KEY` names (readable by `SIM_I_UID` only), trusting a server's host key the first time. Its user has the uid and gid `SIM_I_UID` and `SIM_I_GID` give, so the files it writes stay yours, and it has no sudo. After changing them, rebuild it and remove the `code-server-home` volume.
- **`/terminal/`: GreenGlow Connect**, 5250 sessions in the browser. It signs people on with Sim i's users, and the administrators' group's members are its administrators. It needs a GreenGlow image (`GREENGLOW_TAG`) that serves under `/terminal/` and signs on with IBM i users, and `GREENGLOW_BREAKGLASS_PASSWORD` for its first start.

The other ports (5250, the host servers, the debug server and PostgreSQL's 5432) are published on `SIM_I_HOST` as before. code-server and GreenGlow aren't published at all. Each app is on a Docker network of its own with Sim i and the proxy:

- code-server can't reach PostgreSQL or GreenGlow, but can reach the internet, for git.
- GreenGlow's network is internal, so it reaches nothing but Sim i.

Change the networks in `compose.yaml` when an app needs more. For HTTPS, set `SIM_I_SITE` to the host name and publish 80 and 443 for the proxy (see `compose.yaml`).

New here? [docs/getting-started.md](docs/getting-started.md) walks through loading your source, copying data from a real IBM i, and debugging in VS Code.

### Deploying the published image with compose

The repository's `compose.yaml` builds Sim i from source. To run it on a server instead, use the image from GitHub's registry (see [Releases](#releases) for its tags): no checkout and no .NET SDK, only Docker with the compose plugin. Make a folder for it, with this `compose.yml` in it:

```yaml
# Sim i from ghcr.io, with its PostgreSQL.   docker compose up -d
# The values in ${...} come from the .env file beside this one.
name: sim-i

services:
  postgres:
    image: postgres:17
    restart: unless-stopped
    environment:
      POSTGRES_USER: simi
      POSTGRES_PASSWORD: ${SIM_I_DB_PASSWORD:?set SIM_I_DB_PASSWORD in .env}
      POSTGRES_DB: simi
    volumes:
      - postgres-data:/var/lib/postgresql/data
    healthcheck:
      test: ["CMD-SHELL", "pg_isready -U simi -d simi"]
      interval: 5s
      timeout: 3s
      retries: 20
    # No ports: only Sim i reaches the database, over compose's own network.

  sim-i:
    image: ghcr.io/tamingit/sim-i:${SIM_I_TAG:-prod}
    restart: unless-stopped
    depends_on:
      postgres:
        condition: service_healthy
    env_file: .env   # the users, SIM_I_TLS_NAMES and SIM_I_REMOTE_*
    environment:
      SIM_I_DATABASE: "Host=postgres;Database=simi;Username=simi;Password=${SIM_I_DB_PASSWORD}"
      SIM_I_SOURCE_DIR: /source
    ports:
      # Published unchanged: the port mapper tells clients the ports inside the container.
      # SIM_I_HOST is the address they're published on: 127.0.0.1 for this machine only.
      - "${SIM_I_HOST:-127.0.0.1}:2323:2323"   # 5250 Telnet
      - "${SIM_I_HOST:-127.0.0.1}:992:992"     # 5250 Telnet, TLS
      - "${SIM_I_HOST:-127.0.0.1}:449:449"     # port mapper
      - "${SIM_I_HOST:-127.0.0.1}:8476:8476"   # sign-on
      - "${SIM_I_HOST:-127.0.0.1}:9476:9476"
      - "${SIM_I_HOST:-127.0.0.1}:8475:8475"   # remote command
      - "${SIM_I_HOST:-127.0.0.1}:9475:9475"
      - "${SIM_I_HOST:-127.0.0.1}:8474:8474"   # Network Print
      - "${SIM_I_HOST:-127.0.0.1}:9474:9474"
      - "${SIM_I_HOST:-127.0.0.1}:8473:8473"   # file server
      - "${SIM_I_HOST:-127.0.0.1}:9473:9473"
      - "${SIM_I_HOST:-127.0.0.1}:8080:8080"   # web source editor
      - "${SIM_I_HOST:-127.0.0.1}:4711:4711"   # debug server, for VS Code
    volumes:
      - ${SIM_I_SOURCE:?set SIM_I_SOURCE in .env}:/source:ro
      - sim-i-ifs:/ifs
      - sim-i-certs:/certs

volumes:
  postgres-data:
  sim-i-ifs:
  sim-i-certs:
```

And a `.env` beside it, readable only by you (`chmod 600 .env`), since it holds passwords:

```bash
# Which image: prod, beta, a version (0.2.0), or a branch's name.
SIM_I_TAG=prod
# The database's password. Set it before the first start: PostgreSQL keeps the one it starts with.
SIM_I_DB_PASSWORD=change-me
# The folder on this machine with a folder for each library, as in the Quickstart.
SIM_I_SOURCE=/srv/sim-i/source
# 0.0.0.0 to let other machines connect; 127.0.0.1 for this machine only.
SIM_I_HOST=0.0.0.0
# The name clients connect to, for the TLS certificate Sim i makes on its first start.
SIM_I_TLS_NAMES=sim-i.example.com

# The users (see Users). Change the passwords from .env.example's.
SIM_I_USER=PRTUSER
SIM_I_PASSWORD=change-me-too
SIM_I_EXPIRED_USER=EXPUSER
SIM_I_EXPIRED_PASSWORD=Expired1
SIM_I_LOCKED_USER=LOCKUSER
SIM_I_LOCKED_PASSWORD=Locked12

# Who SAVRSTLIB and SAVRSTOBJ sign on to the real IBM i as (optional).
SIM_I_REMOTE_USER=
SIM_I_REMOTE_PASSWORD=
```

Then, in that folder:

```bash
docker compose up -d                                       # start it, and again at each boot (restart: unless-stopped)
docker compose logs -f sim-i                               # the start-up report on your source
# build changed source: BLDLIB, at a 5250 command line
docker compose pull && docker compose up -d                # move to the newest image of SIM_I_TAG
docker compose cp sim-i:/certs/sim-i.crt .                 # the certificate for TLS clients to trust
```

- **Where things are kept:** the libraries are in the `postgres-data` volume, the IFS in `sim-i-ifs` and the certificate in `sim-i-certs`. They survive `docker compose down` and new images; `docker compose down -v` deletes them. Back up the database with `docker compose exec postgres pg_dump -U simi simi > simi.sql`.
- **Ports:** the ports below 1024 (449 and 992) need nothing special, as the container listens on them. Leave out the lines of servers you don't want reachable, but keep 449 with sign-on and remote command if ACS connects.
- **Exposure:** Sim i is a development tool: the passwords are kept as typed, and the web editor and debug server run code. With `SIM_I_HOST=0.0.0.0`, keep it behind a firewall or VPN and off the internet.
- **The certificate's names** come from `SIM_I_TLS_NAMES` only when Sim i makes the certificate, on the first start. To change them later, delete the volume (`docker compose down` then `docker volume rm sim-i_sim-i-certs`) and start again; clients then need to trust the new certificate.

Docker:

```bash
docker run --rm --env-file .env -e SIM_I_DATABASE="Host=db.example;Database=simi;Username=simi;Password=..." -v sim-i-certs:/certs \
  -p 127.0.0.1:2323:2323 -p 127.0.0.1:992:992 -p 127.0.0.1:8474:8474 -p 127.0.0.1:9474:9474 \
  -p 127.0.0.1:8475:8475 -p 127.0.0.1:9475:9475 -p 127.0.0.1:8476:8476 -p 127.0.0.1:9476:9476 \
  -p 127.0.0.1:8473:8473 -p 127.0.0.1:9473:9473 -p 127.0.0.1:449:449 ghcr.io/tamingit/sim-i:prod
```

- **Ports:** publish each port on the same number: the port mapper tells clients the ports inside the container.
- **Database:** the image keeps everything in the PostgreSQL database `SIM_I_DATABASE` names (compose.yaml runs one beside it). To load source, mount a folder with a folder for each library, and name it with `--source-dir` (or `-e SIM_I_SOURCE_DIR=/source`, which also overrides a `.env` that names a folder on the host): `-v "$PWD/examples/source:/source:ro" ... ghcr.io/tamingit/sim-i:prod --source-dir /source`. The IFS is `/ifs`: mount a named volume there to keep it.
- **Certificate:** the image keeps its certificate in `/certs`. The named volume keeps it from one run to the next, so clients only need to trust it once. Copy out the part to trust with `docker cp <container>:/certs/sim-i.crt .`. Use a named volume rather than a directory: Sim i runs as a non-root user, which can't write to a directory you mount.

With the .NET 10 SDK:

```bash
dotnet run --project src/SimI -- --port 2323 --print-port 8474 --signon-port 8476 --command-port 8475 --file-port 8473 --mapper-port 449
```

Port 449 is below 1024, so outside a container Sim i needs root, or `CAP_NET_BIND_SERVICE`, to listen there.

- **Options:**
  - `--port`: the 5250 port (default 2323).
  - `--print-port`: the Network Print port (default: no Network Print server).
  - `--signon-port`: the sign-on port (default: no sign-on server).
  - `--command-port`: the remote command port (default: no remote command server).
  - `--file-port`: the file server's port (default: no file server).
  - `--mapper-port`: the port mapper's port (default: no port mapper). Clients only ever look for it on 449.
  - `--tls-port`, `--signon-tls-port`, `--command-tls-port`, `--print-tls-port`, `--file-tls-port`: TLS ports for Telnet, sign-on, remote command, Network Print and the file server (default: none). Each but the first needs its server's plain port too.
  - `--tls-cert`: the certificate for the TLS ports (default: one made for this run only).
  - `--tls-name`: another name or address for a certificate Sim i makes. Repeat it, or separate names with commas.
  - `--database`: the PostgreSQL database's connection string (`Host=...;Port=...;Database=...;Username=...;Password=...`). Required, except with `--check`, which makes a database of its own on that server (or the scratch server) and drops it after.
  - `--source-dir`: the folder of source `BLDLIB` builds from, a folder for each library (see [RPG](#rpg)).
  - `--check`: with `--source-dir`, only check the source, report what's in error or isn't supported and exit (code 3 when something is).
  - `--env-file`: the file of settings, such as the [users](#users) (default: `.env`, when there is one).
  - **Settings:** `.env` also sets the address and every port: `SIM_I_BIND`, `SIM_I_PORT`, `SIM_I_PRINT_PORT`, `SIM_I_SIGNON_PORT`, `SIM_I_COMMAND_PORT`, `SIM_I_FILE_PORT`, `SIM_I_MAPPER_PORT`, the five `SIM_I_*_TLS_PORT`s, `SIM_I_TLS_CERT`, `SIM_I_TLS_NAMES`, `SIM_I_DATABASE`, `SIM_I_SOURCE_DIR`, `SIM_I_IFS_DIR` and `SIM_I_WEB_PORT`. The options above win over them, and a blank port leaves that server off. The image sets its own address and ports, so they don't apply in Docker: publish the ports instead.
  - `--bind`: the address to listen on (default `127.0.0.1`).
  - `--trace`: logs each Telnet negotiation step, and each record's length. It never logs a record's contents, or the value of a NEW-ENVIRON variable that can hold a secret (`IBMSUBSPW`, `IBMRSEED`).
- **Listening address:** by default it listens on loopback only. The image passes `--bind 0.0.0.0` so it can be reached from outside the container. Publish it on `127.0.0.1`, as above, unless you mean other machines to reach it.

## Connecting with IBM i Access Client Solutions

ACS doesn't only use the 5250 port. It signs on to the sign-on server first, for example to check the password or to bypass the 5250 sign-on screen, and it finds that server through the port mapper on port 449. After signing on, it uses the remote command server. So Sim i needs all four: Telnet, sign-on, remote command and the port mapper.

1. Start Sim i where the PC running ACS can reach it, with the trace on. Docker is easiest, because it can listen on 449 without root (arguments after the image name are added to the image's own):
   ```bash
   docker run --rm --env-file .env -p 2323:2323 -p 8474:8474 -p 8475:8475 -p 8476:8476 -p 449:449 ghcr.io/tamingit/sim-i:beta --trace
   ```
   Or, as root or with `CAP_NET_BIND_SERVICE`:
   ```bash
   dotnet run --project src/SimI -- --port 2323 --signon-port 8476 --command-port 8475 --mapper-port 449 --bind 0.0.0.0 --trace
   ```
2. In ACS, make a 5250 session with this machine's address as the system, port 2323, and SSL off. For TLS, use port 992 with SSL on, and turn on SSL in the system's connection settings too. ACS must trust Sim i's certificate first: import `sim-i.crt` into ACS's key store, under Tools, then Key Management. If ACS connects by a name or address the certificate isn't for, add it with `--tls-name` and make a new certificate.
3. Sign on as one of the [users](#users) when ACS asks for a user and password. If the session sends that user and password for [automatic sign-on](#what-it-does), the 5250 sign-on screen is skipped. Otherwise, sign on there as well.

If it doesn't connect, the log shows how far ACS got:

- **`mapper` lines:** each service ACS asked the port mapper for. A service Sim i doesn't run says so; that's what ACS wanted next.
- **`signon` lines:** whether ACS signed on, or why it was refused.
- **`rmtcmd` lines:** each command ACS ran and program it called. Sim i answers them all with success; if ACS still stops, the last one is the likeliest to need a real answer.
- **`TLS handshake failed`:** with `certificate unknown`, ACS doesn't trust the certificate yet.
- **`as-hostcnn-s: no such service here`:** recent clients ask for the host connection server, used for multi-factor authentication. They carry on without it.
- **No `connected` line at all:** ACS never reached the 5250 server. Check the address, the port and the firewall.
- **It stops partway:** the last `<-` and `->` lines show which step the client didn't answer.

## Tests

```bash
sudo docker run -d --name sim-i-dev-pg -e POSTGRES_USER=simi -e POSTGRES_PASSWORD=simi -e POSTGRES_DB=simi -p 127.0.0.1:54329:5432 postgres:17
dotnet test SimI.slnx
```

- **Database:** each test's machine gets a database of its own, copied from a template, on the scratch server: PostgreSQL on 127.0.0.1:54329 (user and password `simi`), or the connection string in `SIM_I_SCRATCH_DATABASE`. The databases are dropped when the tests end. CI runs a PostgreSQL service on that port.
- **A real IBM i:** two tests receive objects from a real system, and are skipped unless it's named: `SIM_I_TEST_REMOTE_HOST`, `_USER` and `_PASSWORD`, with `SIM_I_TEST_REMOTE_OBJECTS="MYLIB/CUSTPF MYLIB/ORD*"` or `SIM_I_TEST_REMOTE_LIBRARY=MYLIB` (and `SIM_I_TEST_REMOTE_DATA=*NO` for no records). `SIM_I_TEST_REMOTE_DATABASE`, a connection string, keeps what they receive.
- **Client:** the tests drive Sim i with the 5250 client from GreenGlow Connect, copied into `tests/SimI.Tests/Client`.
- **Sign-on server:** the tests send requests laid out as JTOpen 21.0.7 builds them. The password substitutes and protected passwords in them were computed by JTOpen itself, so they don't share Sim i's password code.
- **Limitation:** where Sim i and that client share code (Telnet, EBCDIC), a mistake made on both sides can't be caught. Checking against other clients, such as ACS, is part of the fidelity work.

GitHub Actions runs the tests and builds the image on every push.

## Releases

`.github/workflows/release.yml` runs the tests, then builds the image and pushes it to GitHub's container registry, `ghcr.io/tamingit/sim-i`.

| What | Image tags |
|---|---|
| A published release `vX.Y.Z-beta` or `vX.Y.Z-beta.N` | `X.Y.Z-beta.N` and `beta` |
| A published release `vX.Y.Z` | `X.Y.Z` and `prod` |
| A push to any branch, such as `feature/login` | the branch name, `feature-login` (`/` becomes `-`), and `preview-sha-<commit>` |

```bash
gh release create v0.1.0-beta.1 --target main --prerelease --generate-notes   # beta
gh release create v0.1.0 --target main --generate-notes                       # prod
docker pull ghcr.io/tamingit/sim-i:feature-login                              # a branch's latest push
```

Other release tags, and releases whose commit isn't on main, are refused. So is a branch whose name would be a release's tag (`prod`, `beta`, `latest`, `1.2.3`). Every night, preview images that haven't been updated for 30 days are deleted, unless a release also carries them. Running the workflow by hand (Actions, Release, Run workflow) lists what would be deleted; turn off `dry_run` to delete it.
