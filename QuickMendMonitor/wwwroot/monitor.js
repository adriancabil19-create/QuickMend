(() => {
    const nowServing = document.getElementById('monitorNowServing');
    const nowCard = document.querySelector('.monitor-now-card');
    const nextList = document.getElementById('monitorNextList');
    const dateLabel = document.getElementById('monitorDate');
    const connectionStatus = document.getElementById('monitorConnectionStatus');
    const fullscreenButton = document.getElementById('monitorFullscreen');
    const soundButton = document.getElementById('monitorSound');
    let requestInProgress = false;
    let lastUpdated = null;
    let lastServing = null;
    let soundOn = false;
    let audio = null;

    // The server decides "today" (Asia/Manila); the display's own clock may
    // be wrong. The date parameter is only kept for the proxy's format check.
    function requestDate() {
        return new Date().toLocaleDateString('en-CA', { timeZone: 'Asia/Manila' });
    }
    const timeFmt = { hour: 'numeric', minute: '2-digit', timeZone: 'Asia/Manila' };

    function tag(text, className) {
        const span = document.createElement('span');
        span.className = 'monitor-tag' + (className ? ' ' + className : '');
        span.textContent = text;
        return span;
    }

    function showNext(items) {
        nextList.replaceChildren();
        if (!items.length) {
            const empty = document.createElement('li');
            empty.className = 'monitor-empty';
            empty.textContent = 'No one is waiting to be called.';
            nextList.appendChild(empty);
            return;
        }
        items.forEach((ticket, index) => {
            const item = document.createElement('li');
            const position = document.createElement('span');
            const number = document.createElement('strong');
            const tags = document.createElement('span');
            position.className = 'monitor-position';
            position.textContent = String(index + 1);
            number.className = 'monitor-next-number';
            number.textContent = ticket.queueNum;
            tags.className = 'monitor-tags';
            if (ticket.priority) tags.appendChild(tag('Priority', 'monitor-tag-priority'));
            if (ticket.appointment) tags.appendChild(tag(ticket.appointment));
            item.append(position, number, tags);
            nextList.appendChild(item);
        });
    }

    // A short two-note chime, only after staff turn sound on (browsers block
    // audio until someone interacts with the page).
    function chime() {
        if (!soundOn) return;
        try {
            audio = audio || new (window.AudioContext || window.webkitAudioContext)();
            const now = audio.currentTime;
            [[880, 0], [660, 0.28]].forEach(([freq, offset]) => {
                const osc = audio.createOscillator();
                const gain = audio.createGain();
                osc.type = 'sine';
                osc.frequency.value = freq;
                gain.gain.setValueAtTime(0.0001, now + offset);
                gain.gain.exponentialRampToValueAtTime(0.35, now + offset + 0.02);
                gain.gain.exponentialRampToValueAtTime(0.0001, now + offset + 0.6);
                osc.connect(gain).connect(audio.destination);
                osc.start(now + offset);
                osc.stop(now + offset + 0.65);
            });
        } catch (error) { console.error(error); }
    }

    const nowRoom = document.getElementById('monitorNowRoom');
    const caption = document.getElementById('monitorNowCaption');
    const captionFil = document.getElementById('monitorNowCaptionFil');
    const roomsList = document.getElementById('monitorRooms');

    // Where the called patient should go, and what each room is serving.
    function showRooms(room, rooms, done) {
        nowRoom.hidden = !room;
        nowRoom.textContent = room ? `→ ${room}` : '';
        caption.textContent = done ? 'Please wait for the next number' : room ? `Please go to ${room}` : 'Please go to the reception desk';
        captionFil.textContent = done ? 'Hintayin po ang susunod na numero' : room ? `Pumunta po sa ${room}` : 'Pumunta po sa reception desk';
        nowCard.classList.toggle('is-done', !!done);
        roomsList.replaceChildren();
        (rooms || []).forEach(r => {
            const li = document.createElement('li');
            const name = document.createElement('span');
            const num = document.createElement('strong');
            name.textContent = r.name;
            num.textContent = r.queueNum || 'Free';
            if (!r.queueNum) li.className = 'is-free';
            li.append(name, num);
            roomsList.appendChild(li);
        });
        roomsList.hidden = !rooms || rooms.length < 2;
    }

    function showServing(value) {
        const none = !value || value === '--';
        // Before the first call of the day, say so instead of showing dashes.
        nowServing.textContent = none ? 'No one called yet' : value;
        nowServing.classList.toggle('is-empty', none);
        if (lastServing !== null && value && value !== '--' && value !== lastServing) {
            // Restart the highlight so a patient who looked away notices.
            nowCard.classList.remove('is-new');
            void nowCard.offsetWidth;
            nowCard.classList.add('is-new');
            chime();
        }
        lastServing = value || '--';
    }

    async function refresh() {
        if (requestInProgress) return;
        requestInProgress = true;
        try {
            const response = await fetch(`/api/live-queue?date=${encodeURIComponent(requestDate())}`, { cache: 'no-store' });
            if (!response.ok) throw new Error('Queue monitor request failed.');
            const data = await response.json();
            showServing(data.nowServing);
            showRooms(data.nowServing && data.nowServing !== '--' ? data.nowServingRoom : null, data.rooms, !!data.nowServingDone);
            const date = new Date(`${data.serviceDate}T12:00:00+08:00`);
            dateLabel.textContent = date.toLocaleDateString('en-PH', {
                weekday: 'long', month: 'long', day: 'numeric', year: 'numeric', timeZone: 'Asia/Manila'
            });
            showNext(Array.isArray(data.next) ? data.next : []);
            fitScreen();
            lastUpdated = new Date();
            connectionStatus.textContent = `Live · updated ${lastUpdated.toLocaleTimeString('en-PH', timeFmt)}`;
            connectionStatus.classList.remove('monitor-error');
        } catch (error) {
            console.error(error);
            connectionStatus.textContent = lastUpdated
                ? `Connection lost · showing the queue from ${lastUpdated.toLocaleTimeString('en-PH', timeFmt)}. Retrying…`
                : 'Cannot reach the queue yet. Retrying…';
            connectionStatus.classList.add('monitor-error');
        } finally {
            requestInProgress = false;
        }
    }

    soundButton.addEventListener('click', () => {
        soundOn = !soundOn;
        soundButton.setAttribute('aria-pressed', String(soundOn));
        soundButton.textContent = soundOn ? 'Sound on' : 'Sound off';
        if (soundOn) chime();
    });

    fullscreenButton.addEventListener('click', async () => {
        try {
            if (document.fullscreenElement) await document.exitFullscreen();
            else if (document.documentElement.requestFullscreen) await document.documentElement.requestFullscreen();
        } catch (error) {
            console.error(error);
            connectionStatus.textContent = 'Full screen is not available in this browser.';
        }
    });
    // In full screen the controls are hidden; press Esc to leave.
    document.addEventListener('fullscreenchange', () => {
        document.body.classList.toggle('is-fullscreen', !!document.fullscreenElement);
        fullscreenButton.textContent = document.fullscreenElement ? 'Exit full screen' : 'Full screen';
    });

    // Keep everything on one screen: shrink the big number if it is wider
    // than its card, and hide "Up next" rows that would run off the bottom.
    function fitScreen() {
        nowServing.style.fontSize = '';
        const room = nowCard.clientWidth * 0.92;
        if (nowServing.scrollWidth > room) {
            const size = parseFloat(getComputedStyle(nowServing).fontSize);
            nowServing.style.fontSize = Math.floor(size * room / nowServing.scrollWidth) + 'px';
        }
        const rows = Array.from(nextList.children);
        rows.forEach(row => { row.hidden = false; });
        const bottom = nextList.getBoundingClientRect().bottom;
        rows.forEach(row => { if (row.getBoundingClientRect().bottom > bottom + 1) row.hidden = true; });
    }
    let resizeTimer = null;
    window.addEventListener('resize', () => {
        clearTimeout(resizeTimer);
        resizeTimer = setTimeout(fitScreen, 100);
    });

    if (document.fonts && document.fonts.ready) document.fonts.ready.then(fitScreen);
    refresh();
    window.setInterval(refresh, 5000);
})();
