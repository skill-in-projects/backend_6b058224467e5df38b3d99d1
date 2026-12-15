# Runbook: when the clinic app misbehaves

Who this is for: whoever looks after the app day to day. Anything that needs the hosting account is not covered here.

## First: open the status page
Go to the Status page (staff key needed). It shows whether the app is running, whether the database answers, and how many booking confirmations are waiting or have failed.

## What you might see

**Visitors see "This app is resting and will be back soon."**
The database is over its monthly limit. Nothing can be fixed from inside the app. Tell the clinic to take bookings by phone and check again later.

**Visitors see "You have tried to book several times in a few minutes."**
The booking limit is working. It clears after the wait shown. If it happens to many people at once, it is probably a shared network, such as the clinic's front desk Wi-Fi.

**The status page says the database is not answering right now.**
Wait a few minutes, then press Check again. Bookings made while it is down may fail. Tell the clinic to take bookings by phone until the database answers.

**Booking confirmations failed after five tries (the number is above zero).**
The confirmation could not be saved. Note the patient names from the day's bookings and contact them to confirm. Staff cannot rerun failed confirmations from the app yet.

**The staff key is refused.**
Check the key with the person who manages it. Never type the key into a chat or email.

## Who to tell
- The clinic manager, for anything a patient could notice.
- If the steps above do not fix it, write down what you saw and when, and bring that to the person who built the app.
