'use strict'
const tiles = document.querySelectorAll('.tile')
for (const tile of tiles) {
  tile.addEventListener('click', () => {
    for (const button of tiles) button.setAttribute('aria-pressed', String(button === tile))
    document.querySelector('#item').textContent = tile.querySelector('strong').textContent
    document.querySelector('#files').textContent = tile.dataset.count
    document.querySelector('#percent').textContent = tile.dataset.share + '% · ' + tile.dataset.size + ' GB'
  })
}
