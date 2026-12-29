// The compare window: plays two files in step. The page draws the window and says how each file
// can be played (Playback.cs); everything that moves is done here, without the server.
(function () {
    'use strict';

    // Where the two files are on the time bar they share. Nothing in here needs a browser.
    function timeline(pair) {
        var line = {
            shift: 0,
            /** How far file B is moved against the bar, in steps of 0.1 seconds. */
            move: function (by) { line.shift = Math.round((line.shift + by) * 10) / 10; },
            /** What file `key` shows at `t`, in seconds of that file. */
            local: function (key, t) { return t - pair[key].offset + (key === 'b' ? line.shift : 0); },
            end: function () { return Math.max(pair.a.offset + pair.a.length, pair.b.offset + pair.b.length - line.shift); },
            clamp: function (t) { return Math.min(Math.max(t, 0), line.end()); },
            /** The picture of the scan before (-1) or after (1) `t`, -1 when there is none. */
            next: function (t, by) {
                var at = pair.frames.map(function (f) { return f.at; });
                return by > 0 ? at.findIndex(function (f) { return f > t + 0.05; }) : at.findLastIndex(function (f) { return f < t - 0.05; });
            },
            /** The picture of the scan at `t`. */
            frameAt: function (t) { return pair.frames.findIndex(function (f) { return Math.abs(f.at - t) < 0.05; }); },
            /** The part of the bar only a clip and its source share, null for two whole copies. */
            clip: function () {
                if (!pair.clip) return null;
                var a = pair.a.offset, b = pair.b.offset - line.shift;
                return [Math.max(a, b, 0), Math.min(a + pair.a.length, b + pair.b.length)];
            }
        };
        return line;
    }

    /**
     * Where to put a stream that should show `x`, from what the browser holds of it.
     * 'wait': more is coming. 'restart': it will not come from this stream. 'end': there is no more.
     */
    function lookUp(ranges, x, from, done) {
        if (x < from - 0.05) return 'restart';
        for (var i = 0; i < ranges.length; i++)
            if (x < ranges[i][1] - 0.08) return Math.max(x, ranges[i][0]);
        if (done) return 'end';
        var last = ranges.length ? ranges[ranges.length - 1][1] : from;
        return x > last + 6 ? 'restart' : 'wait';
    }

    /** How much slower (or faster, below 0) a video plays that is `ahead` of the other one. In steps, and not for less than half a picture. */
    function catchUp(ahead) {
        return Math.abs(ahead) < 0.015 ? 0 : Math.round(Math.max(-0.16, Math.min(0.16, ahead * 3)) * 50) / 50;
    }

    function clock(s, tenths) {
        s = Math.max(0, tenths ? Math.round(s * 10) / 10 : s);
        var h = Math.floor(s / 3600), m = Math.floor(s / 60) % 60, rest = s % 60;
        return (h ? h + ':' + String(m).padStart(2, '0') : m) + ':' + (tenths ? rest.toFixed(1).padStart(4, '0') : String(Math.floor(rest)).padStart(2, '0'));
    }

    if (typeof window === 'undefined') { module.exports = { timeline: timeline, lookUp: lookUp, catchUp: catchUp, clock: clock }; return; }

    // iPhones only have the managed one.
    var Source = window.ManagedMediaSource || window.MediaSource;
    var TIME_SHIFT = 10;       // Playback.TimeShift
    var AHEAD = 12;            // seconds a stream is read ahead
    var IDLE = 30000;          // a paused stream ends after this, and FFmpeg with it
    var SPIN = '<i class="spin"></i>';

    // Both may never answer once the window is closed, and are forgotten then.
    function pause(ms) { return new Promise(function (ok) { setTimeout(ok, ms); }); }
    function once(target, event) { return new Promise(function (ok) { target.addEventListener(event, ok, { once: true }); }); }

    /** One of the two files: its picture while paused, its video while playing. */
    function Side(key, file, root, changed) {
        var pane = root.querySelector('[data-side=' + key + ']');
        this.key = key;
        this.file = file;
        this.changed = changed;
        this.pane = pane;
        this.video = pane.querySelector('video');
        this.img = pane.querySelector('.vid img');
        this.say = pane.querySelector('.say');
        this.time = pane.querySelector('.badge span');
        this.status = pane.querySelector('.p');
        this.methods = file.methods.filter(this.canTry, this);
        this.state = '';
        this.run = null;       // ends what is being loaded
        this.played = false;   // what is seen: the video, or the picture
        this.noPicture = false;
        var side = this;
        this.video.addEventListener('error', function () { if (side.run) side.fail(side.video.error); });
    }
    Side.prototype = {
        get method() { return this.methods[0]; },
        get bad() { return !this.methods.length; },

        canTry: function (m) {
            return m.how === 'file' ? !!this.video.canPlayType(m.type) : !!Source && Source.isTypeSupported(m.type);
        },

        /** This way does not work, whatever the browser said. */
        fail: function (why) {
            console.warn('VDF: ' + this.file.path + ' (' + this.method.how + '): ' + (why && why.message || why));
            this.stop();
            this.methods.shift();
            this.changed();
        },

        stop: function () {
            if (!this.run) return;
            var run = this.run;
            this.run = null;
            run.abort(new Error('stopped'));
            this.played = false;
            this.video.pause();
            this.video.removeAttribute('src');
            this.video.load();
        },

        start: function (x) {
            this.stop();
            this.run = new AbortController();
            if (this.method.how === 'file') {
                this.video.src = '/video/file?path=' + encodeURIComponent(this.file.path);
                return;
            }
            var side = this, run = this.run;
            this.from = this.wanted = x;
            this.done = false;
            this.stream(run.signal).catch(function (e) { if (side.run === run) side.fail(side.video.error || e); });
        },

        stream: async function (signal) {
            var video = this.video;
            var answer = await fetch('/video/stream?path=' + encodeURIComponent(this.file.path) + '&how=' + this.method.how + '&from=' + this.from.toFixed(3), { signal: signal });
            if (!answer.ok) throw new Error('HTTP ' + answer.status);
            var type = answer.headers.get('content-type');
            if (!Source.isTypeSupported(type)) throw new Error('not supported: ' + type);

            var source = new Source(), url = URL.createObjectURL(source);
            video.disableRemotePlayback = true;
            video.src = url;
            await once(source, 'sourceopen');
            signal.throwIfAborted();
            URL.revokeObjectURL(url);
            source.duration = this.file.length + 60; // it may be longer than the scan was told
            var buffer = source.addSourceBuffer(type);
            buffer.timestampOffset = -TIME_SHIFT;
            video.currentTime = this.from;

            var reader = answer.body.getReader();
            for (; ;) {
                var part = await reader.read();
                if (part.done) break;
                for (var full = true; full;) {
                    signal.throwIfAborted();
                    try {
                        buffer.appendBuffer(part.value);
                        full = false;
                    }
                    catch (e) {
                        if (e.name !== 'QuotaExceededError') throw e;
                        await pause(500);
                        await this.forget(buffer, 1, signal);
                    }
                }
                await once(buffer, 'updateend');
                await this.forget(buffer, 10, signal);
                while (buffer.buffered.length && buffer.buffered.end(buffer.buffered.length - 1) - this.wanted > AHEAD) {
                    await pause(200);
                    signal.throwIfAborted();
                }
            }
            if (source.readyState === 'open') source.endOfStream();
            this.done = true;
        },

        /** Takes what has been played out of memory. */
        forget: async function (buffer, keep, signal) {
            signal.throwIfAborted();
            var until = Math.min(this.video.currentTime, this.wanted) - keep;
            if (!buffer.buffered.length || until - buffer.buffered.start(0) < keep) return;
            this.from = Math.max(this.from, until);
            buffer.remove(0, until);
            await once(buffer, 'updateend');
            signal.throwIfAborted();
        },

        /** Brings the video to `x`. 'ready' when it can play from there, 'hold' when its picture only starts later. */
        place: function (x) {
            if (this.bad) return 'bad';
            if (!this.run) { this.start(x); return 'wait'; }
            var v = this.video, target = x;
            this.wanted = x;       // what is loaded depends on it
            if (this.method.how === 'file') {
                if (v.readyState < 1) return 'wait';
                if (!v.videoWidth && v.readyState > 1) { this.fail('only sound'); return 'wait'; }
                if (x > v.duration - 0.08) return 'end';
            }
            else {
                var ranges = [];
                for (var i = 0; i < v.buffered.length; i++) ranges.push([v.buffered.start(i), v.buffered.end(i)]);
                target = lookUp(ranges, x, this.from, this.done);
                if (target === 'restart') { this.start(x); return 'wait'; }
                // Converting gets over many damaged places repacking stops at.
                if (target === 'end' && this.method.how === 'repack' && x < this.file.length - 2) { this.fail('ended early'); return 'wait'; }
                if (typeof target === 'string') return target;
            }
            if (v.seeking) return 'wait';
            if (Math.abs(v.currentTime - target) > (v.paused ? 0.02 : 0.25)) { v.currentTime = target; return 'wait'; }
            if (v.ended) return 'end';
            if (v.readyState < 3) return 'wait';
            return target - x > 0.5 ? 'hold' : 'ready';
        }
    };

    function Player(root, pair) {
        var player = this, line = timeline(pair), listening = new AbortController();
        var $ = function (name) { return root.querySelector('[data-id=' + name + ']'); };
        var overlay = root.closest('.compare-overlay'), track = $('track'), speed = $('speed'), knob = $('knob'), fill = $('fill');
        var changed = function () { draw(); };
        var sides = ['a', 'b'].map(function (key) { return new Side(key, pair[key], root, changed); });
        var playing = false, dragging = false, resume = false, sound = '', idle = 0, last = 0, waiting = 0, leader = null;
        var frame = pair.frame, t = pair.frames[frame].at; // frame: the picture of the scan being shown, -1 for any other place

        // The scan compared the same relative position of both files. If one is longer, that is not the same second.
        function local(side) {
            return !playing && frame >= 0 && !line.shift ? pair.frames[frame][side.key] : line.local(side.key, t);
        }
        function within(side, x) { return x >= 0 && x <= side.file.length - 0.04; }

        // ---- the pictures ----

        // One request per file at a time, and then the latest place: the bar can be dragged faster than FFmpeg reads.
        function still(side) {
            var x = local(side);
            if (!within(side, x)) return;
            var url = '/thumbnail/full?path=' + encodeURIComponent(side.file.path) + '&t=' + x.toFixed(3);
            side.picture = url;
            if (side.loading) return;
            side.loading = true;
            var img = new Image();
            var ready = function (ok) {
                side.loading = false;
                if (listening.signal.aborted || playing) return;
                if (side.picture !== url) still(side);
                side.noPicture = !ok;
                if (ok) { side.img.src = url; side.played = false; }
                draw();
            };
            img.onload = function () { ready(true); };
            img.onerror = function () { ready(false); };
            img.src = url;
        }
        function stills() { sides.forEach(still); }

        // ---- playing ----

        function halt() { sides.forEach(function (s) { if (!s.video.paused) s.video.pause(); }); }

        function go(on) {
            if (on === playing) return;
            clearTimeout(idle);
            playing = on;
            waiting = last = 0;
            leader = null;
            if (on) {
                frame = -1;
                if (t >= line.end() - 0.1) t = 0;
                requestAnimationFrame(tick);
            }
            else {
                halt();
                stills();
                idle = setTimeout(function () { sides.forEach(function (s) { if (s.run && s.method.how !== 'file') s.stop(); }); }, IDLE);
            }
            draw();
        }

        function roll(side, rate) {
            var v = side.video;
            v.muted = sound !== side.key;
            if (v.playbackRate !== rate) v.playbackRate = rate;
            side.played = true;
            if (!v.paused) return;
            v.play().catch(function (e) {
                // The browser wants a click for sound, and the last one was too long ago.
                if (e.name !== 'NotAllowedError') return;
                if (sound) setSound('');
                else go(false);
            });
        }

        function tick(now) {
            if (!playing) return;
            if (!root.isConnected) return player.close();
            // The video that leads says how late it is: the timer stands still in a hidden tab, the videos do not.
            if (leader) t += leader.video.currentTime - line.local(leader.key, t);
            var rate = +speed.value;
            sides.forEach(function (s) {
                var x = local(s);
                s.state = x >= s.file.length - 0.04 ? 'end' : x >= 0 ? s.place(x) : 'before';
                if (x < 0 && x > -4 * rate) s.place(0); // it is about to start
            });
            var ready = sides.filter(function (s) { return s.state === 'ready'; });
            if (sides.some(function (s) { return s.state === 'wait'; })) {
                waiting = waiting || now;
                leader = null;
                halt();
            }
            else {
                waiting = 0;
                leader = ready.find(function (s) { return s.key === sound; }) || ready[0] || null;
                sides.forEach(function (s) {
                    if (ready.indexOf(s) < 0) { if (!s.video.paused) s.video.pause(); }
                    // The other one is a little faster or slower until both are at the same place.
                    else roll(s, s === leader ? rate : rate * (1 - catchUp(s.video.currentTime - local(s))));
                });
                if (!leader) {
                    // Nothing to see here, but there will be: between two clips, or before the first full picture.
                    if (sides.some(function (s) { return s.state === 'before' || s.state === 'hold'; })) t += last ? Math.min((now - last) / 1000, 0.2) * rate : 0;
                    else return finish();
                }
            }
            last = now;
            draw();
            requestAnimationFrame(tick);
        }

        function finish() {
            if (line.end() - t < 1) t = line.end(); // else a file cannot be played any further
            go(false);
        }

        function seek(to) {
            t = line.clamp(to);
            frame = -1;
            leader = null;
            if (!playing) stills();
            draw();
        }

        function jump(by) {
            var next = frame >= 0 ? frame + by : line.next(t, by);
            go(false);
            if (!pair.frames[next]) return;
            frame = next;
            t = pair.frames[next].at;
            stills();
            draw();
        }

        function setSound(key) {
            sound = key;
            sides.forEach(function (s) { s.video.muted = sound !== s.key; });
            root.querySelectorAll('[data-sound]').forEach(function (b) { b.setAttribute('aria-pressed', b.dataset.sound === sound); });
        }

        // ---- what is seen ----

        function message(side, x) {
            var other = side.key === 'a' ? 'B' : 'A', spin = playing && waiting && performance.now() - waiting > 250;
            if (side.bad && playing) return '<b>This file cannot be played</b><span>' + (pair.converts
                ? 'Neither the browser nor FFmpeg gets a video out of it.' : 'The browser does not know its format, and converting is turned off in the settings.')
                + ' The pictures of the scan still work: pause and use the arrows.</span>';
            if (x < 0) return '<b>Starts at ' + clock(t - x) + '</b><span>This part is only in ' + other + '</span>';
            if (!within(side, x)) return '<b>Ended</b><span>This file is ' + clock(side.file.length) + ' long</span>';
            if (playing && side.state === 'end' && x < side.file.length - 2) return '<b>The video stops here</b><span>The rest of the file cannot be read.</span>';
            if (spin && side.state === 'wait') return SPIN + (side.method.how === 'convert' ? '<b>Converting for playback</b><span>Takes a second or two</span>' : '<b>Loading</b>');
            if (spin) return SPIN + '<b>Waiting for ' + other + '</b>';
            if (!playing && side.noPicture) return '<b>No picture here</b><span>FFmpeg cannot read this place of the file.</span>';
            return '';
        }

        function statusOf(side) {
            if (side.bad) return ['Cannot be played, pictures only', 'bad'];
            var convert = side.method.how === 'convert';
            if (playing || side.played) return [side.method.text, convert ? 'now' : ''];
            return ['Original picture' + (convert && !side.run ? '. Play converts it, ' + side.method.text.split(', ')[1] : ''), ''];
        }

        function enable(button, yes) {
            // The keys are heard by the window, which needs the focus a disabled button loses.
            if (!yes && document.activeElement === button) overlay.focus();
            button.disabled = !yes;
        }
        function set(element, text) { if (element.textContent !== text) element.textContent = text; }

        function draw() {
            var end = line.end(), percent = function (x) { return x / end * 100 + '%'; };
            sides.forEach(function (s) {
                var x = local(s), say = message(s, x), status = statusOf(s);
                set(s.time, clock(Math.min(Math.max(x, 0), s.file.length), true));
                if (s.said !== say) s.say.innerHTML = s.said = say;
                set(s.status, status[0]);
                s.status.className = 'p ' + status[1];
                s.pane.toggleAttribute('data-playing', s.played);
            });
            fill.style.width = knob.style.left = percent(t);
            set($('now'), clock(t));
            set($('end'), ' / ' + clock(end));
            var at = frame >= 0 ? frame : line.frameAt(t), n = pair.frames.length;
            set($('frame'), at < 0 ? n + (n === 1 ? ' picture' : ' pictures') : 'Picture ' + (at + 1) + ' of ' + n);
            enable($('prev'), frame >= 0 ? frame > 0 : line.next(t, -1) >= 0);
            enable($('next'), frame >= 0 ? frame < n - 1 : line.next(t, 1) >= 0);
            set($('play'), playing ? 'Pause' : 'Play');
            set($('shift'), (line.shift > 0 ? '+' : line.shift < 0 ? '\u2212' : '') + Math.abs(line.shift).toFixed(1) + ' s');
            track.setAttribute('aria-valuemax', Math.round(end));
            track.setAttribute('aria-valuenow', Math.round(t));
            track.setAttribute('aria-valuetext', clock(t));
        }

        function drawMarks() {
            var end = line.end(), clip = line.clip(), range = $('range');
            $('marks').replaceChildren.apply($('marks'), pair.frames.map(function (f) {
                var mark = document.createElement('div');
                mark.className = 'mark';
                mark.style.left = f.at / end * 100 + '%';
                return mark;
            }));
            range.hidden = !clip || clip[1] <= clip[0];
            if (range.hidden) return;
            range.style.left = clip[0] / end * 100 + '%';
            range.style.width = (clip[1] - clip[0]) / end * 100 + '%';
        }

        function shiftB(by) {
            line.move(by);
            t = line.clamp(t);
            drawMarks();
            if (!playing) stills();
            draw();
        }

        // ---- mouse, fingers and keys ----

        var on = function (element, event, f) { element.addEventListener(event, f, { signal: listening.signal }); };
        on($('play'), 'click', function () { go(!playing); });
        on($('prev'), 'click', function () { jump(-1); });
        on($('next'), 'click', function () { jump(1); });
        on($('less'), 'click', function () { shiftB(-0.1); });
        on($('more'), 'click', function () { shiftB(0.1); });
        root.querySelectorAll('[data-sound]').forEach(function (b) { on(b, 'click', function () { setSound(b.dataset.sound); }); });

        // While the bar is dragged both files show their pictures, and then go on playing.
        var toPointer = function (e) {
            var box = track.getBoundingClientRect();
            seek((e.clientX - box.left) / box.width * line.end());
        };
        on(track, 'pointerdown', function (e) {
            if (e.button) return;
            track.setPointerCapture(e.pointerId);
            dragging = true;
            resume = playing;
            go(false);
            toPointer(e);
        });
        on(track, 'pointermove', function (e) { if (dragging) toPointer(e); });
        var release = function () {
            if (!dragging) return;
            dragging = false;
            if (resume) go(true);
            else stills();
        };
        on(track, 'pointerup', release);
        on(track, 'pointercancel', release);

        sides.forEach(function (s) {
            on(s.pane.querySelector('.vid'), 'click', function () { if (!root.querySelector('.stage.swipe')) go(!playing); });
        });

        var step = 1 / Math.max(pair.a.fps, pair.b.fps);
        // After a mouse click Space plays and pauses again. Whoever got to a button with Tab stays there.
        on(overlay, 'click', function (e) { if (e.detail && e.target.closest('button, label')) overlay.focus(); });
        on(overlay, 'keydown', function (e) {
            if (e.ctrlKey || e.altKey || e.metaKey || e.target.matches('select')) return;
            if (e.key === ' ') {
                // Space presses the button or ticks the box that has the focus.
                if (e.target.matches('button:not([data-id=play]), input')) return;
                if (!e.repeat) go(!playing);
            }
            else if (e.key === 'ArrowLeft') jump(-1);
            else if (e.key === 'ArrowRight') jump(1);
            else if (e.key === ',') { go(false); seek(t - step); }
            else if (e.key === '.') { go(false); seek(t + step); }
            else return;
            e.preventDefault();
        });
        // Some browsers click a button when Space is let go, after all.
        on($('play'), 'keyup', function (e) { if (e.key === ' ') e.preventDefault(); });

        this.close = function () {
            if (listening.signal.aborted) return;
            listening.abort(new Error('closed'));
            playing = false;
            clearTimeout(idle);
            sides.forEach(function (s) { s.stop(); });
        };

        // What had the focus may have gone with the files shown before.
        if (document.activeElement === document.body) overlay.focus();
        setSound('');
        drawMarks();
        stills();
        draw();
    }

    var open = null;
    window.vdf.player = {
        /** After the window was drawn for two files. Without `pair` they are pictures, which only have the swipe line. */
        open: function (pair) {
            this.close();
            var root = document.querySelector('.compare-play'), stage = root && root.querySelector('.stage');
            if (!stage) return;
            var drag = function (e) {
                if (!stage.classList.contains('swipe') || e.type === 'pointermove' && !stage.hasPointerCapture(e.pointerId)) return;
                if (e.type === 'pointerdown') stage.setPointerCapture(e.pointerId);
                var box = stage.getBoundingClientRect();
                stage.style.setProperty('--at', Math.min(Math.max((e.clientX - box.left) / box.width * 100, 1), 99) + '%');
            };
            stage.addEventListener('pointerdown', function (e) { if (!e.button && e.target.closest('.vid')) drag(e); });
            stage.addEventListener('pointermove', drag);
            if (pair) open = new Player(root, pair);
        },
        close: function () {
            if (open) open.close();
            open = null;
        }
    };
})();
