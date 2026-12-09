# Wizard screenshots

Each wizard step references a screenshot by filename. Drop PNGs here and the wizard picks them up;
a step whose image is missing shows a placeholder instead of breaking.

Capture at roughly 1200px wide, crop to the relevant part of the page, and blur any personal data.
Update the `verified` date in `guides.js` whenever the screenshots or the steps are re-checked.

| File | What it should show |
|---|---|
| twitch-register.png | dev.twitch.tv "Register Your Application" form filled in, Client Type = Public highlighted |
| twitch-client-id.png | The application's Manage page with the Client ID field highlighted |
| twitch-activate.png | twitch.tv/activate asking for the code |
| google-new-project.png | console.cloud.google.com "New Project" dialog |
| google-enable-api.png | YouTube Data API v3 library page with the Enable button |
| google-branding.png | Google Auth Platform "Get started" / Branding form |
| google-publish.png | Audience page with the Publish app button and "In production" status |
| google-create-client.png | Create OAuth client with Application type = Desktop app |
| google-client-created.png | The "OAuth client created" dialog showing Client ID and Client secret |
| google-consent.png | Google's permission page for Crosstalk listing only the YouTube permission, with Continue/Allow visible |
| google-unverified.png | Optional, not shown by any step: the "Google hasn't verified this app" screen (only non-owner accounts see it) |
