window.vdf = {
    copyToClipboard: async function (text) {
        try {
            await navigator.clipboard.writeText(text);
        } catch {
            var ta = document.createElement('textarea');
            ta.value = text;
            ta.style.position = 'fixed';
            ta.style.opacity = '0';
            document.body.appendChild(ta);
            ta.select();
            document.execCommand('copy');
            document.body.removeChild(ta);
        }
    },

    getTheme: function () {
        var saved = localStorage.getItem('vdf-theme');
        if (saved === 'light' || saved === 'dark') return saved;
        return window.matchMedia('(prefers-color-scheme: light)').matches ? 'light' : 'dark';
    },

    setTheme: function (theme) {
        document.documentElement.setAttribute('data-theme', theme);
        localStorage.setItem('vdf-theme', theme);
    },

    initTheme: function () {
        var theme = this.getTheme();
        document.documentElement.setAttribute('data-theme', theme);
    },

    getCompareMode: function () {
        var saved = localStorage.getItem('vdf-compare-mode');
        return saved || '';
    },

    setCompareMode: function (mode) {
        localStorage.setItem('vdf-compare-mode', mode);
    },

    // Saves a file the server streamed over the circuit (DotNetStreamReference).
    downloadStream: async function (fileName, streamRef) {
        var blob = new Blob([await streamRef.arrayBuffer()]);
        var url = URL.createObjectURL(blob);
        var a = document.createElement('a');
        a.href = url;
        a.download = fileName;
        document.body.appendChild(a);
        a.click();
        a.remove();
        URL.revokeObjectURL(url);
    },

    // === Results page ===

    // The page object of the current results page, null on the other pages.
    _results: null,
    initResults: function (page) {
        this._results = page;
        this._lookAtGroups();
        if (this._resultsReady) return;
        this._resultsReady = true;

        // Menus are <details>: they open without the server, and close here.
        var closeMenus = function (except) {
            document.querySelectorAll('details.menu[open]').forEach(function (menu) {
                if (menu !== except) menu.open = false;
            });
        };
        document.addEventListener('click', function (e) {
            var menu = e.target.closest('details.menu');
            closeMenus(e.target.closest('.menu-pop button') ? null : menu);
        });
        // A menu at the end of the list opens upwards, and one at the edge of a phone moves into
        // the window. "toggle" does not bubble, hence the capture.
        document.addEventListener('toggle', function (e) {
            var menu = e.target, pop = menu.matches('details.menu') && menu.querySelector('.menu-pop');
            if (!pop) return;
            var list = menu.closest('.results-scroll');
            if (list) pop.classList.remove('up');
            pop.style.marginLeft = '';
            if (!menu.open) return;
            var rect = pop.getBoundingClientRect(), over = rect.right + 8 - document.documentElement.clientWidth;
            if (over > 0) pop.style.marginLeft = -over + 'px';
            if (!list) return;
            var box = list.getBoundingClientRect();
            if (rect.bottom > box.bottom && menu.getBoundingClientRect().top - box.top > rect.height) pop.classList.add('up');
        }, true);
        document.addEventListener('contextmenu', function (e) {
            var row = e.target.closest('.file-row');
            if (!row || e.target.closest('.menu-pop')) return;
            e.preventDefault();
            var menu = row.querySelector('.row-menu');
            closeMenus(menu);
            menu.open = true;
            menu.querySelector('summary').focus({ preventScroll: true });
        });
        document.addEventListener('keydown', function (e) {
            if (e.key === 'Escape') {
                var open = document.querySelector('details.menu[open]');
                closeMenus(null);
                if (open) open.querySelector('summary').focus();
                return;
            }
            if (!vdf._results || e.ctrlKey || e.altKey || e.metaKey || !/^[jkx1-9]$/i.test(e.key)) return;
            if (document.querySelector('.veil, .compare-overlay')) return;
            if (e.target.closest('input:not([type=checkbox]), select, textarea')) return;
            vdf._results.invokeMethodAsync('OnKey', e.key.toLowerCase());
        });
    },
    leaveResults: function () {
        this._results = null;
    },

    // Files can only be opened where VDF runs.
    isLocal: function () {
        return ['localhost', '127.0.0.1', '[::1]'].indexOf(location.hostname) >= 0;
    },

    // After every render: new previews, new groups, and the end of the list if it is not all there yet.
    resultsRendered: function (lookAgain) {
        this.initLazyThumbs();
        if (lookAgain) this._lookAtGroups();
        document.querySelectorAll('.results-scroll .group').forEach(function (group) {
            if (vdf._watched.has(group)) return;
            vdf._watched.add(group);
            vdf._groupObserver.observe(group);
        });

        if (this._endObserver) this._endObserver.disconnect();
        var button = document.getElementById('load-more');
        if (!button) return;
        this._endObserver = new IntersectionObserver(function (entries, observer) {
            // Several entries can arrive at once, and any of them can be the one that shows the end.
            if (!entries.some(function (e) { return e.isIntersecting; })) return;
            observer.disconnect();
            button.click();
        }, { root: document.querySelector('.results-scroll'), rootMargin: '300px' });
        this._endObserver.observe(button);
    },

    // Tells the page which groups have been on the screen, for the question before deleting.
    _lookAtGroups: function () {
        if (this._groupObserver) this._groupObserver.disconnect();
        this._watched = new WeakSet();
        var seen = [], timer = null;
        this._groupObserver = new IntersectionObserver(function (entries, observer) {
            entries.forEach(function (e) {
                if (!e.isIntersecting) return;
                observer.unobserve(e.target);
                seen.push(+e.target.dataset.number);
            });
            if (!seen.length || timer) return;
            timer = setTimeout(function () {
                timer = null;
                if (vdf._results) vdf._results.invokeMethodAsync('OnSeen', seen.splice(0));
            }, 300);
        });
    },

    scrollResultsToTop: function () {
        var list = document.querySelector('.results-scroll');
        if (list) list.scrollTop = 0;
    },
    scrollToGroup: function (number) {
        var group = document.querySelector('.group[data-number="' + number + '"]');
        if (group) group.scrollIntoView({ behavior: 'smooth', block: 'nearest' });
    },

    // Lazy-load thumbnails when they enter the viewport
    _observer: null,
    initLazyThumbs: function () {
        // Only create observer once; just observe new unloaded images
        if (!this._observer) {
            this._observer = new IntersectionObserver(function (entries) {
                entries.forEach(function (entry) {
                    if (entry.isIntersecting) {
                        var img = entry.target;
                        var src = img.getAttribute('data-src');
                        if (src) {
                            img.src = src;
                            img.removeAttribute('data-src');
                            img.addEventListener('load', function () {
                                img.classList.add('loaded');
                            }, { once: true });
                        }
                        vdf._observer.unobserve(img);
                    }
                });
            }, { rootMargin: '200px' });
        }
        // Only observe images that still have data-src (not yet loaded)
        document.querySelectorAll('img[data-src]').forEach(function (img) {
            vdf._observer.observe(img);
        });
    },

    // Swipe comparer — pure JS for fluid pixel-level dragging (no server round-trips)
    initSwipe: function () {
        var el = document.querySelector('.compare-swipe');
        if (!el) return;
        // Called after every render: stepping frames must not wire the handlers up
        // again or throw the slider back to the middle.
        if (el._vdfSwipeReady) return;
        el._vdfSwipeReady = true;

        function updatePos(clientX) {
            var rect = el.getBoundingClientRect();
            var pct = ((clientX - rect.left) / rect.width) * 100;
            pct = Math.max(1, Math.min(99, pct));
            el.style.setProperty('--swipe-pos', pct + '%');
        }

        var dragging = false;

        el.addEventListener('mousedown', function (e) {
            dragging = true;
            updatePos(e.clientX);
            e.preventDefault();
        });
        document.addEventListener('mousemove', function (e) {
            if (dragging) updatePos(e.clientX);
        });
        document.addEventListener('mouseup', function () {
            dragging = false;
        });

        // Touch support
        el.addEventListener('touchstart', function (e) {
            dragging = true;
            if (e.touches.length > 0) updatePos(e.touches[0].clientX);
        }, { passive: true });
        document.addEventListener('touchmove', function (e) {
            if (dragging && e.touches.length > 0) updatePos(e.touches[0].clientX);
        }, { passive: true });
        document.addEventListener('touchend', function () {
            dragging = false;
        });

        // Initial position
        el.style.setProperty('--swipe-pos', '50%');
    }
};

// Apply theme immediately to prevent flash of wrong theme
vdf.initTheme();
