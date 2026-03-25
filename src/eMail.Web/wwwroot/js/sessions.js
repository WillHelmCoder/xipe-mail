window.emailSessions = {
    getSessions: async function () {
        try {
            var response = await fetch('/api/account/sessions', { credentials: 'same-origin' });
            if (response.ok) return await response.json();
            return [];
        } catch (e) { return []; }
    }
};
