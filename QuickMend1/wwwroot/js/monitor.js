(() => {
    const nowServing = document.getElementById('monitorNowServing');
    const nextList = document.getElementById('monitorNextList');
    const dateLabel = document.getElementById('monitorDate');
    const connectionStatus = document.getElementById('monitorConnectionStatus');
    const fullscreenButton = document.getElementById('monitorFullscreen');
    let requestInProgress = false;
    let lastUpdated = null;

    function today() {
        const now = new Date();
        const pad = value => String(value).padStart(2, '0');
        return `${now.getFullYear()}-${pad(now.getMonth() + 1)}-${pad(now.getDate())}`;
    }

    function showNext(items) {
        nextList.replaceChildren();
        if (!items.length) {
            const empty = document.createElement('li');
            empty.className = 'monitor-empty';
            empty.textContent = 'No patients are waiting to be called.';
            nextList.appendChild(empty);
            return;
        }

        items.forEach((ticket, index) => {
            const item = document.createElement('li');
            const position = document.createElement('span');
            const number = document.createElement('strong');
            position.className = 'monitor-position';
            position.textContent = String(index + 1).padStart(2, '0');
            number.textContent = ticket.queueNum;
            item.append(position, number);
            nextList.appendChild(item);
        });
    }

    async function refresh() {
        if (requestInProgress) return;
        requestInProgress = true;
        try {
            const response = await fetch(`/api/queue/monitor?date=${encodeURIComponent(today())}`, {
                cache: 'no-store'
            });
            if (!response.ok) throw new Error('Queue monitor request failed.');
            const data = await response.json();
            const date = new Date(`${data.serviceDate}T00:00:00`);
            nowServing.textContent = data.nowServing || '--';
            dateLabel.textContent = date.toLocaleDateString(undefined, {
                weekday: 'long',
                month: 'long',
                day: 'numeric',
                year: 'numeric'
            });
            showNext(Array.isArray(data.next) ? data.next : []);
            lastUpdated = new Date();
            connectionStatus.textContent = `Live · Updated ${lastUpdated.toLocaleTimeString([], {
                hour: 'numeric',
                minute: '2-digit'
            })}`;
            connectionStatus.classList.remove('monitor-error');
        } catch (error) {
            console.error(error);
            connectionStatus.textContent = lastUpdated
                ? `Connection lost · Showing queue from ${lastUpdated.toLocaleTimeString([], { hour: 'numeric', minute: '2-digit' })}`
                : 'Unable to load the live queue. Retrying…';
            connectionStatus.classList.add('monitor-error');
        } finally {
            requestInProgress = false;
        }
    }

    fullscreenButton.addEventListener('click', async () => {
        try {
            if (document.fullscreenElement) {
                await document.exitFullscreen();
            } else if (document.documentElement.requestFullscreen) {
                await document.documentElement.requestFullscreen();
            }
        } catch (error) {
            console.error(error);
            connectionStatus.textContent = 'Full screen is unavailable in this browser.';
        }
    });

    refresh();
    window.setInterval(refresh, 5000);
})();
